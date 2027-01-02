# Statement import runbook

This runbook covers the Plan 2 import surface: supported statements, service
bounds, review and commit lifecycle, duplicate policy, parser deployment, and
migration recovery. It is operational guidance, not a replacement for the
product brief or `docs/plans/02-statement-import.md`.

## Supported statements

**Current scope (2026-11-22, Plan 2 revision 10; extended by accepted Thread
#29 and Thread #17 Requirement v1).** The product accepts FNB CSV/ZIP, generic
mapped CSV, the Standard Bank PDF production profile, the supplied FNB Private
Wealth Credit Card PDF profile and the supplied FNB Fusion Private Wealth
Cheque PDF profile documented below. The Standard Bank preset applies to the
operator-supplied statement shape: 612x792 points, one fixed masthead image per
page, AES-256 revision 6 encryption with an empty user password, and the
documented metadata/header/row/postamble/footer forms. The originals disable the
text-copy permission bit; the operator explicitly accepted import after
empty-user authentication, and no owner password is supplied. A PDF that
requires a nonempty user password, uses unsupported protection, or carries an
unapproved layout or image is rejected before a review is created. The
historical PDF implementation verdict `963d287e-c3e0-4214-ba9d-1aac0750ac9f`
remains NO-GO and is not relabelled. Thread #6 records later code reviews, the
operator's acceptance of two documented limitations (owner-path extraction and
crafted source-word omission), and a limited contract/evidence GO; implementation
acceptance and publication remain separate decisions.

| Source            | Accepted shape                                                                                               | Notes                                                                                                                                                                                                                                                                                                                                                                                   |
| ----------------- | ------------------------------------------------------------------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| FNB CSV           | Six-line preamble, seventh-line `Date,Amount,Balance,Description` header, four fields per row                | The balance column is ignored. Preamble and balance never persist or display.                                                                                                                                                                                                                                                                                                           |
| FNB ZIP           | Exactly one root-level `.csv` entry                                                                          | No nested paths, directories, extra entries, traversal, or expansion beyond 10 MB.                                                                                                                                                                                                                                                                                                      |
| Standard Bank PDF | Standard Bank 612x792 text statement with the one approved masthead asset and the documented metadata/table/postamble forms | AES-256 V5/R6 with an empty user password is accepted, including the originals' disabled text-copy bit; no owner password is supplied. Exactly one approved fixed masthead image per page; other images and layouts reject. Balances, available balance and summary values are ignored and never stored. No OCR or arbitrary Standard Bank layouts. |
| FNB Private Wealth Credit Card PDF | Supplied 595.2x841.92 text layout: summary page plus transaction pages with card groups, Straight Facility and Budget Facility columns, and a printed statement date | Straight Facility activity only; any non-zero Budget Facility amount refuses as `budget_facility_unsupported`. Card dates resolve against the printed statement date; no coverage period is proposed, so the customer confirms coverage. A transaction before the confirmed start keeps its true date with a `date_before_coverage` warning; a transaction after the end remains `date_outside_period`. Missing primary descriptions are flagged `description_unavailable` and need an optional customer description, an explicit keep-without-description decision, or a skip before commit. Card/account identifiers and metadata are never returned, stored or logged. No OCR, card-by-card splitting, or other card layouts. |
| FNB Fusion Private Wealth Cheque PDF | Supplied 595.2x841.92 text layout with and without the FNB verification stamp: summary page, posted transaction table across pages, closing/turnover footer or continuation page and optional legal-only pages | Posted dates come from the transaction row and resolve against the printed statement date; the printed statement period is proposed for confirmation. Rows outside customer-confirmed coverage remain `date_outside_period`. Printed credit/debit turnover counts and sums must equal the extracted rows. Balances, accrued charge columns, summaries, stamps and legal text are never transactions. Missing primary descriptions are flagged `description_unavailable` and need an optional customer description, an explicit keep-without-description decision, or a skip before commit. Account, personal, stamp and verification-reference metadata are never returned, stored or logged. No OCR or other FNB layouts. |
| Generic CSV       | Customer-confirmed header line, delimiter, columns, date format, decimal/thousands separators, and sign mode | Columns are addressed by zero-based index. Mapping and coverage changes require a new review. The FNB preamble shape is excluded independently of the selected delimiter, including quoted metadata labels; a header line inside it is rejected. A boundary requires a recognized transaction header or an explicit FNB title, so ordinary description-first data is not misclassified. |

### FNB Private Wealth Credit Card PDF extraction

The card profile requires the selectable text layer and the supplied two-page
layout (page 1 summary followed by the transaction table page; additional pages
without supported structure are refused). Every page's printed `Page N of M`
marker must match the document, and the title, statement date, payment-due date
and summary labels must be present. The parser reads the card table positionally,
ignores supplementary `Foreign Amount:` lines, and does not store card numbers,
masked card identifiers, addresses or statement metadata.
Raster images in the supplied layout (including images covering unavailable
description text) are permitted and never interpreted or OCR'd; a page with no
extractable text refuses as `text_pdf_required`. The transaction table ends at
the Budget amount column; a tiny vertical control/reference glyph column in the
right page margin is ignored and never treated as a row, date or amount.

Every transaction row must have an establishable date and signed amount. Card
subtotals must equal their card's signed detail, the summary's Used amount must
equal the card subtotal sum, and the printed opening/closing balances must equal
the card and account-level detail reconciliation. Missing transaction pages,
unexplained lines, malformed dates or amounts and reconciliation mismatches
refuse as `unsupported_layout` before a review is created. A printed statement
date resolves each `dd MMM` row: a day/month on or before the statement day/month
uses the statement year, a month later than the statement month resolves to the
previous year, and a same-month day later than the statement day is treated as
ambiguous and refuses as `unsupported_layout` instead of guessing a year. The
card statement prints no coverage period, so no coverage dates are proposed; the
capture screen shows the earliest and latest extracted transaction dates as
read-only context without filling in or substituting for customer-confirmed
coverage. When the customer confirms coverage dates, earlier-dated card rows remain valid at their printed
date with a `date_before_coverage` warning in review; the confirmed coverage
range stored on the import and used by reports is never widened. Later-dated
rows keep the ordinary `date_outside_period` validation.

Rows with no text in the primary description column are flagged
`description_unavailable`. Any readable secondary text is preserved, with the
ordinary `No description` display fallback when none exists. The original source
value remains in its source values (empty when no text was extracted), so
clearing an entered description restores the original matching identity; a
literal `No description` in extracted text remains distinct from an absent
description. The customer may enter an optional description for that transaction;
a saved description replaces the display and matching text for that row. Such a
row cannot be committed until the customer enters a description, ticks
`Keep without description`, or marks it skipped; the server enforces this as
`description_decision_required`. Entering a description or keeping the row
changes only that explicit decision and stores no new source metadata; an
unacknowledged row is never silently committed. Existing CSV and Standard Bank
flows keep their existing empty-description warning behavior.

### FNB Fusion Private Wealth Cheque PDF extraction

The cheque-account profile requires the selectable text layer and the supplied
FNB Fusion text layout, with or without the FNB verification stamp. Closing
Balance and the turnover summary may appear at the bottom of the last table
page or on a continuation page that does not repeat the table heading. Every
page's printed `Page N of M` marker must match the document, and the
product title, printed statement period, statement date and summary anchors
must be present. The parser accepts both stamped and unstamped copies as bank
statement inputs; the stamp adds no authenticity, ownership or transaction
meaning. Raster images, including the verification stamp and images covering
unavailable description text, are permitted and never interpreted or OCR'd; a
page with no extractable text refuses as `text_pdf_required`.

The printed statement period is proposed for coverage, and the customer still
confirms ZAR and the inclusive coverage dates before preparing a review. Each
posted row is read positionally: its printed `dd MMM` posting date comes only
from the date column, never from a card-reference date or verification stamp.
The year resolves to the latest matching date on or before the printed statement
date, and the resolved date must fall within the printed statement period. Rows
outside the customer-confirmed coverage keep the ordinary `date_outside_period`
validation; this cheque layout has no earlier-date exception. Credit rows are
positive, debit rows negative. Readable primary and secondary description text
is preserved, including card references printed on a row. Summary metadata,
balances, accrued-charge columns, repeated table headings, closing balance,
turnover labels, stamps and legal text are never transactions, and balances are
not imported or reconciled.

Every page marked by the document must be present, and a table page cannot start
after the closing/turnover footer or appear as legal-only text. A continuation
page without table headings is accepted only when it has a valid Closing
Balance line and no transaction rows before it; after the turnover summary it
may carry legal text. The parser compares the extracted credit and debit row counts and exact cent totals with
the printed `No. Credit Transactions` and `No. Debit Transactions` turnover
figures. Missing pages, malformed dates or amounts, unexplained table lines,
turnover mismatches and unsupported layouts refuse as `unsupported_layout`
before a review is created. No account number, customer name, address, stamp
reference or full verification reference is returned, stored or logged. The
separate optional bounded source basename is handled as described under
privacy below.

Rows with no text in the primary description column are flagged
`description_unavailable`. Readable secondary text is preserved, with the
ordinary `No description` display fallback when none exists. The original source
value remains in its source values (empty when no text was extracted), so
clearing an entered description restores the original matching identity; a
literal `No description` in extracted text remains distinct from an absent
description. The customer may enter an optional description for that transaction;
a saved description replaces the display and matching text for that row. Such a
row cannot be committed until the customer enters a description, ticks
`Keep without description`, or marks it skipped, enforced by the same
`description_decision_required` guard as the card profile.
Re-uploading the same file or a matching stamped/unstamped copy suppresses
already imported occurrences. The imported transaction retains whether its
extracted description was unavailable, so a later same-date, same-amount match
with an unavailable description on either side is flagged as an uncertain match
even when the first copy had secondary text. Both FNB PDF profiles block commit
on such a match until the customer chooses to skip the incoming row, import it
as a distinct transaction, or replace the existing transaction's custom
description with the readable incoming description. The replacement choice is
bound to one exact same-profile candidate; when several existing records qualify
the review requires an explicit target choice, and server validation checks the
selected transaction's profile, customer, account and unavailable-description
state before updating. Replacement updates the existing transaction description,
matching text, source-description uncertainty and identity without importing a
second transaction and without changing its category or tags. Readable near
matches remain advisory warnings, distinct repeated rows still require a
within-file group decision, and other formats keep their existing near-match
policy. Provenance is tracked separately as readable, unavailable or unknown.
Unknown-provenance matches require skip or
include-as-distinct and never authorise overwriting the existing description;
only known-unavailable transactions can be selected for replacement. A bounded
Refresh duplicates run loads current visible candidates and recomputes totals and
payload accounting when an upgraded review has no visible candidate list.

### Standard Bank PDF extraction

**Active for the supported production profile.** The approved shape is the
Standard Bank 612x792 statement supplied for this work. Every page must carry
exactly one fixed masthead image in the measured masthead region: 656x225, no
mask, and the approved JPEG asset (or the synthetic test asset with its matching
filter). Position, dimensions and encoded identity are checked; the available
image bounds do not expose the placement matrix, so a compensated rotation is
not detected. Every extracted word and line is checked against the page frame.
The parser accepts the first-page and later-page metadata forms, the
six-column transaction table, `STATEMENT OPENING BALANCE`, continuation
descriptions, the complete terminal postamble, and the two legal footer lines.
Printed period proposals are used only when unambiguous; otherwise the customer
confirms inclusive coverage dates, and an optional explicitly confirmed
`century` resolves a two-digit year. Anything outside this profile rejects as
`unsupported_layout` or `text_pdf_required` with no review or finance effect.
Crafted extra words in metadata, opening-balance value, postal/address or
postamble slots may be omitted; that is an operator-accepted source-truth
limitation, not a claim that every crafted variant is preserved.

The 2026-11-05 independent review of the earlier generic C-PDF-1 implementation
returned NO-GO. That verdict remains historical and is not relabelled. Later code
reviews and the operator's accepted limitations are recorded on Thread #6; the
fallback rules below still govern the non-production shapes exercised by
synthetic tests and do not authorize guessing a new real-bank layout.

The fallback parser does not read text in reading order and does not skip rows
above a header, below a footer, or below a fixed Y coordinate. Every
non-whitespace extracted line on every page is classified:

- **Candidates.** Any line with a populated date or flow cell becomes a
  candidate before value validation. Malformed dates, malformed or missing
  amounts, flow-only rows, and printed zero remain visible; Balance is never an
  amount fallback. Multiple populated flow cells are invalid. A dated row whose
  description is exactly `Summary` or `Total payments` is still a transaction.
- **Continuations.** Description-only text attaches only when it occupies the
  description band with the established alignment and spacing and has one
  preceding candidate. Orphans, competing attachments, and a continuation
  sequence closed by a cover, summary, blank page, or incompatible table reject
  the document. Cross-page continuation is limited to one bounded leading
  bridge on the immediately following table with compatible column bands; the
  bridge is consumed on first attachment, and every later continuation must
  meet the ordinary positive-gap check. A distant first fragment or below-footer
  residue rejects. A footer ends same-page continuation eligibility without
  preventing a trailing row from continuing on the next page.
- **Recognised non-transaction structures.** Exact synthetic cover lines, a
  complete printed statement period, `Summary`/`Statement summary`/`Account
  summary` headings, complete `Page n`, `Page n of N`, and `Continued on page n`
  footers in the footer position, exact `Opening balance`/brought-forward rows
  before transactions, exact `Closing balance`/carried-forward rows in the
  terminal suffix, and exact `Total payments`/`Total deposits`/`Total bank fees`
  rows with one well-formed amount in their own flow band and only permitted
  terminal totals, closing/carried-forward balances and footers afterward. A
  later recognized Summary/cover/period/header also prevents total exclusion;
  checking only for later transactions is insufficient. Cover and summary
  headings on a headerless page must sit in the approved top-of-page region.
  A repeated complete same-page header is consumed only when its boundaries stay
  within the fixture tolerance and no word changes semantic columns; a
  conflicting header rejects before any row is interpreted. Account, Customer
  and Branch metadata in the preamble rejects before row promotion. A heading
  does not authorise unrelated text; any other unexplained text rejects.
- **Images.** The production profile requires exactly the one approved masthead
  image per page in the measured region; a missing, different, relocated,
  masked, wrong-filter or wrong-dimension image rejects. A compensated rotation
  that preserves the outer rectangle is not detected because the available
  image bounds do not expose the placement matrix. On the fallback path, an
  unsupported raster image rejects as `text_pdf_required` before text
  classification. A text header does not bypass the check, and a small image is
  not assumed to be decoration.

This is a conservative text-only subset. Real-bank logos, unusual metadata, and
layouts outside the synthetic fixtures may be rejected; that is a safe
rejection, not a claim of broad real-bank certification. No OCR, image
interpretation, vector or annotation analysis, new parser dependency, or
balance use is added.

**User-facing copy (CPDF-N2, corrected 2026-11-22; extended for Thread #29).**
`encrypted_pdf` means a nonempty user password or unsupported protection.
`text_pdf_required` covers a PDF with no readable text **or an unsupported
image**; it is not proof that every rejected file lacks a text layer.
For the FNB Private Wealth Credit Card profile, `budget_facility_unsupported`
means the statement shows Budget Facility activity. For both FNB PDF profiles,
`description_decision_required` means a row with an unavailable description
still needs an entered description, an explicit keep-without-description decision,
or a skip before commit.
The upload component and the server-action error map use these messages and list
both cheque and credit-card PDF presets in the supported-format copy.

The importer does not support OCR, scanned or image-only PDFs, PDFs that
require a nonempty user password, arbitrary Standard Bank layouts,
multi-currency values, balances, bank feeds, split transactions, or
auto-categorisation. The application verifies the empty-user AES-256 profile and
does not require, request or supply an owner password. A crafted empty-owner
file may be opened by the PDF library through the owner path; that is the
operator-accepted self-injection limitation, not an owner-access feature. Dates
and ZAR must be confirmed before preparing a review. Source date, description,
signed amount, account, and source are immutable after preparation.

The upload screen labels each financial account with its institution and warns
when the detected statement bank disagrees with that institution. A review cannot
be prepared until the customer either selects a matching account or explicitly
confirms the mismatch. The warning is advisory metadata guidance; it does not
change the immutable account/source association or relax any import guard.

## Category decisions and safe recovery

The import review is the only place where a category decision is attached to
the import. Each accepted suggestion, changed category, clear, restore and
shared assignment is a review draft until commit. A successful commit applies
the deliberate decisions to the included transactions and confirms those
categories; untouched suggestions and undecided rows stay unconfirmed. A
failed review edit leaves the previous review version in place. A version
conflict or a write with no confirmed reply stops further editing and commit
until the review is reloaded; reload the review, check the displayed version,
and deliberately make the decision again. There is no automatic retry.

### Commit states

- **Confirmed success.** The statement is created and the browser opens it.
  The recovery record is cleared. No additional category confirmation is
  needed.
- **Review expired or refused.** The review or statement is gone when the
  backend says so; the page reports the fixed outcome and does not claim an
  import was created. A category or tag that became unavailable is reported
  before any import is created.
- **Uncertain.** The browser could not receive a well-formed reply, the session
  expired, the request was throttled, or the review read is unavailable. The
  page keeps one opaque commit attempt in this tab's session storage, stops
  editing and commit, and offers **Check earlier commit**. Do not upload the
  statement again and do not start a second attempt from another tab. Reload the
  review and use the same check; a verified receipt opens the exact statement.
- **Confirmed missing or deleted.** A missing committed receipt, while the
  current sign-in can still read the review, means this attempt did not create
  an import. A deleted receipt means an import for this review was committed
  and then deleted; the deleted response does not prove it was this exact
  attempt, so check Imports and do not treat it as a new import. If the review
  or attempt is not readable under the current sign-in, the page keeps the
  record and reports that the attempt cannot be proven; sign back in as the
  customer who started the commit and check again.
- **Different attempt.** If a receipt exists for a different commit digest, the
  page reports that a different attempt was confirmed and does not claim this
  attempt succeeded.

### Recovery steps

1. Keep the review tab open if possible. The mounted page retains the attempt
   even when browser storage is blocked.
2. After a reload, return to the same review route. The page offers **Check
   earlier commit** when the opaque attempt is still in this tab's session
   storage. The check sends only the frozen review, version and summary hash.
3. If storage was blocked and the attempt is no longer in memory, the page says
   it cannot verify the attempt. Check Imports before starting a new review;
   re-uploading is not a safe substitute for an unverified exact attempt.
4. If the check succeeds, the browser opens the statement. If it reports an
   uncertain state, keep the tab and check again later. An expired, deleted or
   conflicting receipt is terminal for that exact attempt.
5. Do not delete or abandon a review to force a second commit while an earlier
   attempt is unconfirmed. Delete only a statement you have identified in
   Imports, and remember that its old commit receipt remains tombstoned.

## Service bounds

| Bound                                 | Value                                             |
| ------------------------------------- | ------------------------------------------------- |
| File size / decompressed ZIP payload  | 10,000,000 bytes each                             |
| Multipart envelope                    | 10,100,000 bytes; options metadata at most 64 KiB |
| Data rows                             | 20,000 including invalid rows                     |
| PDF pages                             | 200                                               |
| Extracted PDF characters              | 2,000,000                                         |
| Parser deadline                       | 30 seconds for CSV and PDF parsing                |
| Concurrent parsers                    | 2 per backend process, shared by CSV and PDF      |
| Description length                    | 4,096 Unicode scalars                             |
| Open reviews per customer             | 5                                                 |
| Sanitized review payload per customer | 50 MiB                                            |
| Review lifetime                       | 24 hours absolute                                 |
| Abandoned/Expired header retention    | 30 days                                           |
| JSON review mutation body             | 256 KiB; at most 200 row decisions per request    |
| Reconciliation candidate page          | 5 candidates; page 1–4000                         |
| Reconciliation comparison work        | 20,000 existing candidates; 250,000 comparisons   |
| Active evidence page                  | 20 decisions per page; evidence_page 1–1000       |

A request that exceeds a bound fails with a fixed safe error and no partial
finance records. Parser exhaustion is a safe failure, not silent truncation of
the duplicate policy. Full rejected files never enter a review or history.

## Raw retention and privacy

Raw uploads are read request-locally and discarded after inspect, prepare, or
failure. The browser keeps the selected `File` only in component memory and
re-sends it with confirmed options. Reviews store sanitized mapped rows,
warnings, duplicate annotations, decisions, and the optional bounded source
basename (never a path, raw bytes, preamble, balance, account metadata, or
parser diagnostic). The basename is shown in the active Imports screen, on
the prepared review view, on the committed Import history row, and in the
Previous imports list for the matching owned account and format.

Logs, audit events, URLs, and error response bodies never contain transaction
descriptions, amounts, statement contents, user-defined category or tag names,
source filenames, or preambles. Authorized inspect, review, candidate query and
statement responses do contain the mapped descriptions and amounts the customer
is reviewing or comparing; that is the product content, not an error or log
surface. Candidate details are released only by the authorized, review-version
keyed candidate query; compact stored review state keeps IDs and reason codes.
Audit entries use generated identifiers and counts only. The selected file basename is shown on the active Imports page and sent
as optional `source_filename` metadata with both inspect and prepare requests
(never as the multipart filename, which stays `statement.bin`). Inspect parses
request-locally and persists nothing; prepare strips path components, validates
a 255-rune bounded control-character-free basename, and stores it on the
prepared review, which is copied to the committed statement and returned in
import history. It never enters logs, audit events, URLs, telemetry, fingerprints
or duplicate identity.

## Review lifecycle

1. **Inspect** parses request-local bytes and returns detection, mapping
   choices, proposed dates, required confirmations, and at most 20 preview
   rows. It persists nothing.
2. **Prepare** re-sends the file with confirmed ZAR, coverage dates, and
   mapping. It creates a `Prepared` review with a version, summary hash,
   duplicate snapshot, reconciliation candidate evidence and 24-hour expiry.
   Optional `correction` binds a re-upload to a live supporting statement and
   its version; wrong, stale, missing or mismatched account/profile/date/
   fingerprint sources fail closed with `409 review_stale` and no review is
   created. No transactions exist yet.
3. **Review** reads the durable rows, oldest transaction date first by default.
   The review table and statement detail request the backend's maximum page
   size of 200 rows by default; the review still offers 25, 50, 100, 150 or
   200 rows per page. The list can be narrowed to repeats in file, possible
   duplicates, rows excluding duplicates (suppressed exact duplicates, overrides, within-file
   repeats and near matches), rows excluding possible previous import matches
   (`comparison=exclude`, which removes any row with reconciliation comparison
   edges), or untagged rows; these filters combine with the
   date order. “Hide rows with possible previous import matches” only changes
   which rows appear on screen. It does not skip rows, change any saved choice,
   or remove a blocker on another page. It can also be narrowed by a
   case-insensitive literal substring
   of the description through a private POST query; the filter text never
   enters URLs, logs, browser storage or telemetry, and clears when the review
   view reloads. The same private query supports pending-only filtering across
   all pages and a bounded row-specific candidate page keyed to the expected
   review version. Cross-format offers are shown side by side with source,
   occurrence, date, amount, description/missing-primary indication, reason,
   hidden state and reporting-date preview; date clues are explained in plain
   language as clues, not verified purchase dates. Pending decisions block
   commit across all pages and show a conditional `new if kept` projection.
   Invalid rows must be skipped. Repeated identical rows
   require a keep-all, skip-all, or per-row decision. A row
   that matches an existing occurrence is suppressed unless explicitly
   overridden. Tag suggestions are unselected and combine the customer's
   active tag names, explicit aliases, and the customer's own historical tag
   choices for the generated merchant key; exact tokens rank before truncated
   prefixes. The merchant key drops common bank-framing words such as `POS`,
   `purchase`, `payment`, `card`, `debit`, `credit`, `transfer`, `fee`,
   `statement`, `account` and `reference`, and drops any word the customer
   lists under Settings → Ignored keywords; a description with no substantive
   words left produces no key and no key-based suggestion. Ignored keywords
   affect only suggestion matching and never rewrite descriptions, aliases or
   search. Category suggestions use explicit aliases first, then confirmed
   category history for the exact merchant key, and when that key has no
   category, a bounded fallback from confirmed history for a similar merchant
   family (same leading merchant token or compound brand suffix such as
   Woolworths or Spar/SuperSpar). When a category is determined from the
   customer's aliases or confirmed history, the review preselects it as an
   unconfirmed default. The table keeps compact tag/category summaries; when
   no tag or category is selected and a suggestion applies, the summary shows a
   direct Use action in place of None or Uncategorised. Open Classify on any
   row to see all suggestions, change or clear its category, manage tags, or
   create a new tag or category and assign it immediately. During an
   open review, explicit categories saved on categorisable rows also offer a
   separate temporary suggestion for untouched rows in the same merchant
   family (exact key, leading token, or compound suffix such as Spar/SuperSpar);
   this same-review helper applies the same built-in filter and the customer's
   ignored keywords, the suggestion is never preselected or applied
   automatically and conflicting similar-row choices suppress it. The customer can change or clear the
   selection before commit. A deliberate review decision is confirmed at
   commit; an untouched suggestion stays unconfirmed and can be changed or
   deferred in Transactions after import.
4. **Refresh** recomputes duplicate and comparison evidence under the account
   lock. It preserves explicit reconciliation choices, skips and selected tag
   IDs when their evidence and effect are unchanged, but resets overrides,
   group decisions and changed reconciliation choices that depend on changed
   evidence; the customer must renew confirmation and review any new competing
   candidate. Legacy reviews lacking reconciliation state refresh without
   forced per-row decisions and without guessing prior targets.
5. **Commit** atomically creates the statement, included transactions, tag
   links, reconciled counts, active comparison evidence (and retires a
   correction's previous support decisions under its version), account version
   bump, and a receipt, then purges the review payload. It recomputes the full
   eligible comparison graph under locks and refuses stale evidence, unresolved
   ambiguity, shared-target reuse, invalid combinations or a stale correction
   source before effects. The transaction categories are the customer's deliberate
   review decisions or, for untouched rows, the stored suggestion with
   `category_confirmed = FALSE`. A new review is required for any later source
   change. The browser freezes the exact commit attempt before sending it; that
   attempt is the only basis for recovery after a lost reply.
6. **Abandon or expiry** purges the review rows and configuration (including
   temporary reconciliation state) and retains only a minimal terminal header
   for 30 days. Neither action can undo a committed import or its saved
   reconciliation evidence. Expiry cleanup locks the review header before
   deleting its child rows, matching the commit/edit lock order.

### Suggestion sources (2026-11-09)

Import-review tag suggestions are advisory and start unselected. They combine
the customer's active tag names, explicit aliases from Settings, and the
customer's own historical tag choices for a generic merchant key. Exact tokens
rank before truncated-prefix matches. They never auto-apply and never read
another customer's history.

The merchant key is derived from the first two significant description tokens
after excluding one-character, numeric and English month tokens, a built-in
bank-agnostic framing list, and the customer's own ignored keywords from
Settings (stored per customer; excluded keywords may shorten or null the key).
Customer-specific bank wording such as a statement prefix is added under
Settings → Ignored keywords rather than a built-in bank list. That section
lists the built-in words read-only from the backend and refuses an entry made
only of built-in words so a saved keyword is never a silent no-op. Ignored
keywords apply to same-review, historical and family suggestion matching only;
they do not change stored descriptions, aliases or transaction search. If the
review page cannot read the customer's ignored keywords, same-review suggestions
from other rows are paused and a retry notice is shown rather than treating the
failed list as empty.

Category suggestions use the same alias/history composition but contribute no
tag. Pattern:

- An explicit alias category wins over the most frequent historical category
  for the generic merchant key.
- Only active, owned, non-system categories are eligible, and historical counts
  include only confirmed categories.
- A determined category is the row's visible default with
  `category_decided = FALSE`. It is not a confirmation.
- Accepting the displayed suggestion, changing the category, or clearing it
  sets `category_decided = TRUE`. Accepting sends the exact displayed
  suggestion UUID, not "use whatever is suggested now". A refresh keeps an
  untouched default in sync with the latest suggestion and preserves a
  deliberate choice.
- Skipped, invalid, suppressed-without-override and unresolved repeated rows
  are not offered to the new acceptance, batch or quick-chooser controls.
- Batch selection is explicit UUIDs, limited to 200 rows per request, and
  survives page, sort and filter changes only while the review version is
  unchanged. A version change clears the batch and requires fresh selection.
  The quick chooser advances to the next eligible row only after an acknowledged
  choice; a repeated or delayed activation for the previous row is ignored.

Commit writes each included row's effective category and records
`category_confirmed = category_decided`. A row that commits Uncategorised because
no category was determined, or because the customer cleared it, carries the
matching provenance. A deliberate review choice is confirmed at commit; an
untouched suggestion remains unconfirmed. After commit the customer can still
confirm, change or defer the category in Transactions.

### Absolute commit expiry (revision 6)

The initial expiry check rejects an already-expired review; it does not reserve
the right to commit. After selected tag locks and validation, the commit checks
the persisted deadline again using PostgreSQL `clock_timestamp()`. It checks
once more immediately before committing, after tentative writes and the existing
test seam. A database time equal to or later than the deadline returns
`410 review_expired` and rolls back the attempt, including the statement, rows,
tag links, receipt, account version change and review-payload purge. These
checks also apply without tags and when every incoming row is suppressed. The
final check admits the commit; it does not promise that disk flush or the HTTP
response finishes before the deadline.

The original review payload remains until normal cleanup; it cannot authorize
new effects after expiry. A receipt from an earlier successful commit is
resolved before these checks, so the same request can still replay that result
after the original review deadline. Do not extend the deadline or delete a
receipt to recover an operation; prepare a new review for new work.

**Focused evidence (2026-11-08):** the selected-tag lock regression observed an
actual PostgreSQL wait and deadline crossing. Before the fix it returned `201`
where `410` was required; after the fix it returns `review_expired` without
durable effects. Four additional post-tag/final-commit scenarios also returned
`201` before correction; the corrected suite covers both boundaries, tagged and
untagged reviews, and fully suppressed imports. A new test replays the original
receipt after its deadline through a fresh test host. The three import test
classes passed **69/69** against the dedicated `argus_test` database. This is
test-host and PostgreSQL evidence, not a live development-service exercise.

### Counts

`total_rows = imported_count + suppressed_count + skipped_count` on every
review and committed statement. In the cross-format UI, "new" corresponds to
imported, "already represented" to suppressed (exact occurrences, FNB
replacements and explicit confirmations each once) and skipped to explicit
skips, including exact rows explicitly reclassified as skipped. `categorised_count`
is a separate projection of included rows with a non-null category selection;
it is not a reconciliation bucket. Invalid rows are included in total and count
as skipped for reconciliation, but commit still requires each invalid row to
be explicitly skipped. A nonempty valid review may commit with zero new
transactions when every valid row is already represented; that is an honest
suppressed statement, not an empty file, while an all-skip attempt still
returns `no_included_rows`. Possible-duplicate, override, reconciliation
candidate/pair/ambiguous/pending/exact/confirmed counts are overlapping
annotations, not extra buckets. Statement summaries keep import-time counts
separate from the current active decision count and paged evidence.

### Duplicate policy

- Exact fallback identity is the account-scoped date, signed cents, and
  normalized description. A versioned SHA-256 key and occurrence slots make
  repeated legitimate rows possible.
- Cross-import matching consumes existing occurrences once. Stable source IDs
  are paired first, then compatible ID/anonymous rows, then anonymous rows;
  the matcher uses maximum-compatible pairing rather than first-fit.
- Within-file repeats require a deliberate decision; the importer never
  silently drops identical rows.
- Near matches use the same account, the exact transaction date, and the same
  amount, with token-set Jaccard similarity of at least 0.5. A same-date,
  same-amount row whose description is unavailable or empty is also surfaced as
  a possible duplicate even when description similarity is low, so a missing
  description cannot silently hide a match. Near matches are warnings and
  default to included; they never suppress a row by themselves.
- The statement fingerprint protects whole-statement repeats. A repeat commit
  is refused unless the customer explicitly confirms a statement override.
  Hiding does not release fingerprint protection.
- Hidden transactions still own identity slots and still suppress duplicates.
  Deleting a statement releases only its own slots.
- Cross-format CSV/PDF comparison is a separate review evidence layer described
  below. It never widens the near-match warning, exact identity, fingerprint,
  occurrence or FNB replacement rules.

### Cross-format CSV and PDF reconciliation

**Offers and defaults.** The review compares `generic_csv`, `fnb_csv` and
`fnb_zip` against `standard_bank_pdf`, `fnb_credit_card_pdf` and
`fnb_cheque_pdf` in either import order, using parsed source type rather than
file extension. Offers consider valid incoming rows and owned transactions on
the same account, including hidden ones, after exact occurrence, within-file,
override and explicit skip reservations. Exact reservations are retained once
even though the row is stored skipped; they are not released as ordinary skips.
For non-exact rows on the opposite format the offer is:

- the same actual calendar date and equal signed cents, regardless of text
  overlap (F2 and T); or
- exactly one calendar day apart in either direction, equal signed cents,
  readable primary text on both sides, and either identical nonempty normalized
  descriptions (F4) or the narrow date-clue comparison below (X).

No other date window, amount tolerance, currency conversion, opposite-sign or
cross-account pairing is added. Equivalent rows with contradictory trusted IDs
in the same namespace, and a stable ID with changed financial fields, are not
offered as duplicates; changed-field matches remain warnings only. Offers from
the same graph are one edge per existing transaction ID; exact reservations
cannot be reused. A single eligible offer is advisory and defaults to a new
purchase. More than one eligible offer makes the row ambiguous and blocks
commit until the customer explicitly chooses one match, keeps it separate or
skips it.

**Date-in-description clue (X).** The clue uses only the two already mapped
normalized descriptions and structured row dates. A standalone unambiguous
calendar date in one description is supported in `d/M` or `d/M/yyyy` slash form
surrounded by whitespace. A yearless date uses the other row's year and must
match its day and month, including across New Year. An explicit year must agree.
Ambiguous day/month readings such as `03/04`, invalid dates such as `30/02`, a
date matching only its own row, more than one date in either description,
attached/partial numeric text such as `0031/03`, non-slash separators, a missing
primary side or mismatching remaining words produce no date-derived offer. The
matching span is omitted only for comparison after collapse of whitespace and
ordinary case normalization; the remainder must be nonempty and equal to the
entire other normalized description. No fuzzy fallback or placeholder
comparison applies. The stored review reason identifies the side carrying the
agreeing date (`incoming_date_clue` or `existing_date_clue`) and review copy
explains the clue in plain language using the original descriptions and dates.
It is not a verified purchase date. Neither structured date, stored description,
identity key, fingerprint, coverage, reporting date nor correction-file
verification changes. X negative controls produce no candidate offer,
suppression or date change.

**Choices and commit.** PATCH decisions accept
`reconciliation_action` (`match`, `separate`, `skip`, `reset` or
`acknowledge_exact` for a pending correction of a now-exact row) and
`match_target` only for `match`. PATCH accepts at most 200 explicit decisions
per request. A skip cannot be combined with a keep command for that row.
Matching is one-to-one within the review:
existing occurrences and incoming rows each participate at most once; a taken
target remains visible as unavailable, and a row cannot be resolved by row
order. Once one row confirms a shared target, every other undecided competitor
for it must still resolve explicitly even if it was originally single. Clearing
or resetting a claim does not silently resolve a competitor's pending decision.
Explicit skip creates no transaction and no confirmation. Keep-separate creates
the normal new transaction. Group keep is not a cross-format decision; group
skip skips its members and clears claims. The older same-profile FNB ambiguity
guard is preserved: skip resolves it, distinct requires both an override and an
explicit cross-format separate choice when a comparison candidate exists, and a
validated single-target description replacement remains a represented outcome
that is never a cross-format confirmation. A match cannot bypass that guard.

Conflicting duplicate commands, stale versions, missing/foreign/occupied
targets, match plus skip/override/replacement combinations and forged targets
are rejected without state change. Pending evidence returns fixed pending reasons
(`ambiguous`, `claimed`, `description`, `previous`, `changed`, `correction_exact`); commit refuses
the whole import with `400 duplicate_decision_required` while any pending
decision exists, including decisions off the visible page. The review exposes a
bounded pending-only query across all pages and a row-specific candidate page
keyed to the expected review version (at most five candidates per page, pages
1–4000). Filter combinations inconsistent with either mode are rejected.
Reviews needing comparison decisions also fail closed when the account import
version, saved evidence, summary hash or decision graph is stale.

**Durability and correction.** Each review row binds a review slot from its
position in the original sorted signature multiset before customer edits.
Within an open review, an unchanged refresh, category-only edit and restart
preserve explicit separate, skip and match choices, target and evidence.
Changed evidence clears an old choice and requires reconsideration. A pending
row without a comparison candidate or exact protection still offers explicit
keep-separate and skip choices.
Refresh re-reads earlier decisions from live scoped history; it does not
restore deleted target or supporting-statement references. Equivalent
later uploads may show an earlier decision with its supporting statement and
previous target as context, but never copy a target or manufacture a
confirmation; indistinguishable signature groups and conflicting prior
decisions require fresh decisions. A newly exact copy remains exact. To correct
a mistaken match the customer re-reviews the later supporting statement (for
example the later CSV or PDF whose incoming row was matched), not the owner
statement. Correction prepare options carry `{correction:{id,version}}`; the
upload must match that support's customer, account, source profile, confirmed
dates, fingerprint and version, and the account/profile/date fields stay fixed.
Every prior active match or skip for the support is shown and must be affirmed
or changed explicitly. If an occurrence is now exact, the customer can accept
exact protection or explicitly skip it; accepting exact protection adds no row
and records no match. Refresh and commit refuse a correction whose bound support
or decisions are no longer current. Commit rechecks them under locks. A repeat
of the same statement still needs the ordinary explicit statement-repeat
acknowledgement, not a row override. Commit atomically
creates a fresh statement/receipt, saves the new dispositions, retires the
selected support's superseded decisions and advances that support's version;
existing purchases keep their original owner, dates, descriptions, categories,
tags and visibility. An all-skip correction with no represented/new row still
returns `no_included_rows` and leaves prior decisions intact. Deleting the
support never revives retired decisions; deleting the owner cascades its
transactions and target evidence. Hiding or deleting a supporting statement
changes only its own coverage/evidence, not the target transaction. Uploads are
not retained: without the later file correction is unavailable and saved
activity stays unchanged. An expired or deleted review cannot be resurrected by
retry.

**Counts and evidence.** `total_rows = new + represented + skipped` remains the
row equation. Represented rows include exact occurrences, FNB replacements and
explicit cross-format confirmations, each once; explicit skips are not
confirmations. Review and statement summaries separately report candidate rows
(single versus ambiguous), pairs, pending decisions, exact suppressions and
confirmed matches; these counters are an overlapping projection, not extra
buckets. A pending review shows the included count only as an explicitly
conditional projection (`new if kept`) and never treat it as saved inclusion or
permission to commit. Statement detail shows immutable import-time
`reconciliation_counts` separately from `active_decisions` and separately paged
active evidence (`evidence_page`, 20 per page) with slot/decision/target dates
and owner context, independent of owned rows and delete counts. Evidence state
stores compact transaction IDs, versions and reason codes; descriptions are
fetched only through the authorized, version-bound candidate query. Logs,
audit entries, error bodies, URLs, telemetry and browser storage do not contain
reconciliation descriptions or amounts; stale reads clear old target ids and
candidate details and mark the review for refresh. Existing report predicates
and first-counted-date behaviour are unchanged.

## Commit recovery and uncertain responses

The review UUID is the commit operation ID. The receipt binds the expected
review version and summary hash to one result.

- After a durable commit, retrying the same operation with the same body returns
  the same statement and counts with `replayed: true`, including after restart.
- Reusing the operation with different version or hash returns
  `409 idempotency_conflict`.
- A connection loss around commit is an unknown outcome until the receipt is
  read. Retry the same commit; do not create a new review.
- A failure before commit rolls back every statement, transaction, tag link,
  and receipt. The review is retryable only while it remains valid.
- Deleting a statement marks its receipt `Deleted`. An old commit retry returns
  `410 import_deleted`; it never recreates data. A fresh review can import the
  deleted occurrences again.

## Statement lifecycle

- **History** lists committed statements only, including hidden ones, with
  stable `(created_at DESC, id DESC)` cursor pagination. Failed, abandoned, and
  draft reviews are not history.
- **Hide/restore** changes only the parent statement flag and increments the
  statement and child transaction versions. It never changes an individual
  transaction hide flag. Effective visibility is
  `statement.is_hidden OR transaction.is_hidden_by_user`.
- **Delete** permanently removes the statement and exactly its owned
  transactions and tag links, plus its own active decision evidence and
  decisions whose target transaction it owned. It does not adopt or delete
  another import's suppressed rows or promote supporting evidence to an owner.
  Deleting a supporting statement affects only its coverage and evidence; a
  fresh review may admit the occurrence again subject to any other still-live
  occurrence. Hiding a support changes only its visibility/coverage, not the
  matched target.
- Individual transaction deletion is not exposed. Hiding is the reversible
  transaction-level operation; permanent deletion is statement-level only.

## PDF parser child deployment

**Active.** The `standard_bank_pdf`, `fnb_credit_card_pdf` and
`fnb_cheque_pdf` presets launch this child for inspect and prepare after the
account, ZAR, period and upload guards pass. A rejected child result creates no
review or finance record.

PDF extraction runs in a child mode of the backend assembly:

```bash
dotnet argus.Server.dll --parse-statement-pdf
```

The child starts before configuration, migrations, logging, or web services.
It reads a bounded binary request frame from standard input and writes bounded
sanitized JSON to standard output. The parent enforces the 30-second deadline,
drains and discards standard error, bounds resident memory at 384 MiB, and uses
the two process-wide parser admission slots shared with CSV. The child has no
database or network responsibilities and does not execute document actions,
embedded files, links, or scripts.

On Linux the child joins its own process group (`setpgid`). The parent
terminates that group on timeout, cancellation, or an output bound, and also
when the root has already exited while a descendant still holds an inherited
pipe. `Process.Kill(entireProcessTree)` alone does nothing once the root is
gone, so group termination is the cleanup that reaches those descendants. If a
parent process disappears, the child still exits on input closure or its own
30-second watchdog; the parent is not required to reap it.

The process tests exercise both launch forms: the apphost-free build output and
the published release output (`dotnet argus.Server.dll`). They also cover a
descendant that outlives its root and an abrupt parent death with the input pipe
closing.

The process tests exercise a descendant that outlives its root, an abrupt parent
death with the input pipe closing (the child is confirmed alive on a valid
incomplete frame before the kill), production process-group membership, and the
apphost-free and published launch forms. Bounded cleanup waits attach a
late-fault observation to unfinished tasks instead of blocking indefinitely.

Deployment requirements:

- The published backend output must contain the server assembly and runtime
  configuration so the child can run without `dotnet run`.
- The runtime must allow child processes, process-group signalling, and bounded
  pipe I/O. A platform that forbids child processes cannot use the Standard
  Bank PDF preset.
- The backend request timeout and proxy body limits must admit the 10.1 MB
  multipart envelope. Do not raise the global trust boundary to compensate.
- The child is not a kernel sandbox. The bounds are service controls; use the
  platform's process isolation for stronger isolation.

## Baseline and recovery

The baseline creates reviews, receipts, identity and fingerprint constraints,
statement/account consistency and tag-link ownership; the separate
`StatementReconciliationEvidence` migration adds nullable review comparison
state/counts and the customer-scoped `statement_reconciliations` table with
forced RLS and least-privilege runtime grants. It infers no decisions from past
imports. Normal startup validates the exact supported latest catalog without
making schema changes; only explicit maintenance `migrate` may advance a
verified first-only target. See [database maintenance](persistence-migration-runbook.md)
for preparation and refusals. Keep incompatible databases unchanged. For an
existing baseline, prefer a forward fix and preserve receipts and transactions;
deleting data or restoring a backup needs separate authorization.

## Verification battery

From `backend/`:

```bash
dotnet format argus.Server.csproj --verify-no-changes
dotnet format tests/argus.Server.Tests/argus.Server.Tests.csproj --verify-no-changes
node ../scripts/run-backend-tests.mjs
dotnet build -c Release
dotnet publish argus.Server.csproj -c Release --no-restore
dotnet list argus.Server.csproj package --vulnerable --include-transitive
```

From `frontend/`:

```bash
npx audit-ci@^7 --config ./audit-ci.jsonc
npm run lint
npm run test
npm run build
npm run test:e2e
```

Use `node scripts/run-backend-tests.mjs` from the repository root for
PostgreSQL-backed tests. It starts and verifies a fresh Docker cluster rather
than connecting to any configured database. Parser-only tests need no database.

The parser evidence includes genuinely encrypted PDF fixtures (RC4-128 with an
empty user password and AES-128 with a non-empty user password), parent-death
and inherited-pipe process cases, and the apphost-free and published-output
launch forms. The import evidence includes concurrent commit/abandon/delete/tag/
account races, review quota growth at creation and PATCH, dense identical-row
matching and refresh, and a 10,000-row commit followed by receipt replay.

### C-PDF-1 first-pass evidence (2026-11-05, superseded)

**This first C-PDF-1 implementation pass was reviewed NO-GO and is retained
only as history. The root-cause correction and its evidence follow later in this
section.**

Source baseline: branch `plan/02-statement-import`, HEAD
`496f34ab39a792b090753ed4e2215562fe0ea15d`, with the existing Plan 2 working
tree preserved. Parser blob
`fdcd2e1dbdf48888ad89fe46b5ebe97821f270ad` replaces the pre-correction
`af33c4c716de9844bda6279b502b90cac7c8832a`. Test-source blobs:
`StatementParserTests.cs` `2de428dc43e91816861de65684a45f1eef73b26b`,
`StatementSafetyTests.cs` `bebbaaff23bab16ca9ae7c74eb30b9d810567ad4`,
`StatementParserProcessTests.cs` `bba5f5e1172d4609708812df828080e16ccfa57b`,
`StatementFixtureBuilder.cs` `515c7b3a4b5c30571f5f0dc4edbc2b50ed542121`, and
`StatementImportContractTests.cs` `cf5c622f6e1c9be63cfe5e3beab3ce9d4947e360`.
The governing Plan and public contracts were not changed by this correction.

Before the correction, the bounded readiness probes accepted `-1000.00` and
`20` while omitting the payment from a headerless page, and accepted a text
header with a large raster body unless coverage reached 25%. After the
correction, synthetic PDF bytes through the real parser and the published child
reject all three amount probes, period-plus-headerless residue, last-page
residual text, and any raster image, with fixed safe errors. Authenticated HTTP
inspect and prepare on the isolated test database create no review, statement,
transaction, row, or receipt when the parser rejects; a PDF with a missing-date
payment remains preparable, commit is refused with `invalid_rows` until the row
is explicitly skipped, and the committed counts reconcile.

Evidence strength: parser and process results are unit/synthetic integration
through the real child boundary. HTTP results are integration over the isolated
PostgreSQL test database. No real customer statement, browser import journey, or
deployment observation is claimed.

Full battery on the recorded baseline: backend `dotnet format` both projects
PASS; `dotnet test` **197/197 PASS**; Release build 0 warnings/0 errors;
`dotnet publish` PASS; vulnerability scan reports no vulnerable packages.
Frontend `audit-ci` PASS; lint PASS; Vitest **169/169 PASS**; production build
PASS; Playwright **17/17 PASS**.

**Review status (2026-11-05):** the first-pass baseline was independently
reviewed **NO-GO** with 6 HIGH and 2 MEDIUM findings. The root-cause correction
replaced the implementation baseline; it did not supersede that independent
verdict. A fresh independent review of the corrected baseline also returned
**NO-GO**; see the fresh review status below.

**Architect disposition (2026-11-05):** the eight findings are covered by the
existing approved revision 3; no acceptance criterion, invariant, phase scope,
supported bank layout, frontend or schema contract changes. C-PDF-1 Section I
defines the corrective processing order and actual-PDF/process/authenticated
regression matrix. The work order has since been implemented and verified below.
The earlier 197/169/17 passes remain historical evidence only. No publication or
additional review was requested.

### C-PDF-1 root-cause correction evidence (2026-11-05)

Source baseline: branch `plan/02-statement-import`, HEAD
`496f34ab39a792b090753ed4e2215562fe0ea15d`, with the existing Plan 2 working
tree preserved. Parser blob
`5215c496da50e33da59778eb444c011e13fdc166` replaces the reviewed first-pass
`fdcd2e1dbdf48888ad89fe46b5ebe97821f270ad`. Test-source blobs:
`StatementParserTests.cs` `94d57040b3defaf639a9e69e16346f439f58079e`,
`StatementSafetyTests.cs` `63f460a5b36bfada6e1758ef4c25b2d34c1f7605`,
`StatementParserProcessTests.cs` `3ead5976000acf6689bf5176939e807073b999b2`,
`StatementFixtureBuilder.cs` `515c7b3a4b5c30571f5f0dc4edbc2b50ed542121`, and
`StatementImportContractTests.cs` `82a75afc85ed815d4da4683ae23107a369d328fb`.
The governing Plan, public contracts, frontend and schema were not changed by
this correction.

Before the parser fix, the new independent regressions failed on the reviewed
baseline: focused parser/safety **19 failed / 117 passed of 136**, and
authenticated contract **6 failed / 23 passed of 29**. The failures covered the
conflicting second header (deposit/flow reversal and Balance-as-fees), unknown
preamble metadata, negative-X residue, stale cross-page continuation, mid-page
headless headings, above-header source-line reuse, zero-day rejection, and
terminal-total suffix lookahead. After the correction, focused parser/safety
**138/138 PASS**, authenticated contract **29/29 PASS**, and full backend
**231/231 PASS**. The published child exercises the compatible/conflicting
header cases, tolerated-column ambiguity, metadata, negative-X row/total, far
and distant continuations, below-footer residue, preamble Summary closure,
mid-page heading, source-line control, zero-day boundaries and the full
terminal suffix; the direct published-child canary probe confirms no source
canary on standard error.

Recorded tolerances: top-of-page headings use the upper 120 points of the page
(the fixtures place masthead/period content at Y=780–820 on 842-point pages);
the cross-page bridge is the leading slot within 80 points below the header
(fixture header 800, first continuation 770); same-page repeated headers use
the existing 6-point compatibility tolerance plus a semantic-column check; and
ordinary continuation spacing remains a positive gap of at most 12 points.

Full battery on the corrected baseline: backend `dotnet format` both projects
PASS; `dotnet test` **231/231 PASS**; Release build 0 warnings/0 errors;
`dotnet publish` PASS; vulnerability scan reports no vulnerable packages.
Frontend `audit-ci` PASS; lint PASS; Vitest **169/169 PASS**; production build
PASS; Playwright **17/17 PASS**.

Evidence strength: parser and process results are synthetic actual-PDF unit and
process integration through the real child boundary; authenticated results are
integration over the isolated `ARGUS_TEST_DATABASE_URL` database. No real
customer statement, browser import journey, or deployment observation is
claimed.

**Fresh independent review of the corrected baseline (2026-11-05):** request
`963d287e-c3e0-4214-ba9d-1aac0750ac9f` returned **NO-GO** with 0 CRITICAL,
4 HIGH, 2 MEDIUM and 1 LOW (immutable SHA-256
`b10e23a04e326881ef402532c7b6c5ee5090f03f0bd72876c8b4119e64ff3b7b`). The
original I1–I6/N3/N4 probes are fixed, but CPDF-R1 (conflicting-header residue
and exact-tolerance bypasses), CPDF-R2 (colon-attached metadata), CPDF-R3
(aligned pre-header Summary fragment), CPDF-R4 (off-page top/footer roles),
CPDF-N5 (closing-balance suffix placement), CPDF-N6 (Phase 2 test-shape gaps)
and CPDF-N7 (wording) remain. The corrected baseline is not accepted. The
residual findings and the separate real-statement blockers are tracked in
follow-up Thread #6. No further PDF review was requested. The separate CSV-only
Plan 2 implementation was published through PR #1 at 78a43e4; Thread #4 is
operator-accepted and Thread #5 is unblocked for Plan 4 planning. PDF remains
disabled/deferred to Thread #6. No deployment occurred.

## Workspace handoff

Committed statements remain the source of the read-only row list shown on
Imports. Classification, category confirmation, tag changes and the individual hide flag
belong to the Transactions workspace; each statement links to its rows there and to each
owned row's detail page. Statement visibility still owns the parent layer, so a
parent-hidden row is restored from Imports first. See
`docs/transaction-workspace-runbook.md` for filters, version conflicts, frozen
bulk snapshots and recovery. This handoff does not change any import count,
fingerprint, occurrence, receipt, visibility or deletion behaviour described
above.

## Safe error codes

The production PDF profile adds no route or password field. Private acceptance
must not print real rows, filenames or diagnostics. The historical PDF NO-GO is
not relabelled by this implementation; the revision-10 final implementation
review is separate.

Opt-in private specimen checks run only when `ARGUS_PRIVATE_FNB_CARD_PDF_DIR` or
`ARGUS_PRIVATE_FNB_CHEQUE_PDF_DIR` points at an authorized private folder. They
publish only pass/fail and row counts. The cheque check requires the 75-row,
77-row and 111-row specimens; the 77/111 rows alone do not satisfy the accepted
75-row evidence, and it also accepts a 135-row continuation-page specimen when
present. Per-specimen date/amount sequence comparison requires an
authorized expected sequence and is marked `NOT RUN` when that material is
absent; aggregate checks alone do not claim sequence accuracy.

`413 file_too_large`; `415 unsupported_format`; `400 invalid_request`,
`unsupported_encoding`, `unsafe_archive`, `encrypted_pdf`, `text_pdf_required`,
`unsupported_layout`, `processing_limit`, `format_confirmation_required`,
`invalid_rows`, `duplicate_decision_required`, `no_included_rows`;
`429 rate_limited`, `import_busy`; `404 not_found`; `409 review_stale`,
`version_conflict`, `statement_repeat`, `idempotency_conflict`,
`account_archived`, `identity_conflict`, `tag_unavailable`,
`category_unavailable`; `410 review_expired`, `import_deleted`;
`500 internal_server_error`. `pdf_import_deferred` remains a client/enum
compatibility value for old responses; the active backend no longer returns it.
Foreign review/import IDs return `404`, not `410`. Error bodies never include
source text, filenames, or exception details.
