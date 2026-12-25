# The 1.0 checklist

What has to be true before Commonage is called 1.0, how each condition is checked, and where it stands today. It is
written down so that it is checked, not remembered. The plan behind it is in
[plan-m28-toward-1-0.md](plan-m28-toward-1-0.md), part 3.

Status written on 2026-11-23, on top of v0.5.0 with M28 parts 1 and 2 merged; the upgrade rows and the version lists were brought up to 0.8.0 on 2026-11-28. **Not every condition is met, and this page says
which.** Nothing here changes how the program behaves.

## What 1.0 means

The version number does not wait for a group. 1.0 is tagged when every condition marked "machine" below is met and the
others are met or consciously accepted by the maintainer. A real group running it for a season (the first row) is a
condition for calling 1.0 **supported**, as decided in the plan (decision 4); until then the release notes say that no group has
yet run it for a season.

Where a condition is checked by a machine, it is checked by a named test or script, so the claim can be run again.

## The conditions

| # | Condition | Checked by | Status |
|---|---|---|---|
| 1 | A real group has run it for a season | A written note from the group (their name only if they agree). Not something a test can show. | **Not met.** No group has reported yet (see the roadmap). Needed for "supported", not for the number. |
| 2 | The upgrade works from every 0.x minor | `scripts/test-update.sh` in CI: job `update` (newest earlier release) and the matrix job `update-from` (each earlier minor), both in `ci.yml`, run on every pull request. | **Met.** `update` and `update-from-0.1` to `update-from-0.5` passed in CI (checked on #76 and #77); `update-from-0.6` was added with 0.7.0 and `update-from-0.7` was added with 0.8.0 and `update-from-0.8` with 0.9.0 and `update-from-0.9` with 0.10.0. The matrix covers every earlier minor with an image; see below. |
| 3 | Export and import round trip | `ExportImportTests` in `tests/Commonage.Tests`. | **Met, with the limits below.** |
| 4 | A support policy | [SUPPORT.md](../SUPPORT.md) and the "Which versions get fixes" section of [SECURITY.md](../SECURITY.md). | **Met.** Confirmed by the maintainer (Seb H.) on 2026-11-23: security fixes go to the newest minor only; older versions update through it. |
| 5 | A second person can release | [handover.md](handover.md): a second reviewer of the `release` environment, or a written handover. | **Not met.** The handover is written; no second approver exists. |
| 6 | No open `LEAK` from the privacy review, and no known accepted limit missing from `security.md` | The last dated review, below, and [security.md](security.md). | **Reviews done for M28; a final review before the tag is still to do.** |
| 7 | Accessibility and translations | `AccessibilityTests` in `tests/Commonage.BrowserTests` (axe, every page; a new page must be added) and `TranslationTests` in `tests/Commonage.Tests`. | **Met by tests.** Real phones and screen readers have not been tested (see below). |

### 2. The upgrade, in detail

What `scripts/test-update.sh <minor>` does: it takes the **newest release of that minor that has a published image**, starts it
in the production setup with the demo content, makes a backup with **that release's own** `scripts/backup.sh`, tries an update
to a deliberately broken image that fails after the database was upgraded, checks that the old version, `.env`, checkout and
database all come back, refuses an unknown release, a wrong version and an update over changed files, then updates to the
code in the pull request, checks that updating to the version it is already on changes nothing, and finally restores the old
release's backup into the new version (the app upgrades that database when it starts) and checks the content is back.

Which minors are covered: the published images are 0.1.1, 0.2.0, 0.3.0, 0.4.0, 0.4.1, 0.5.0, 0.6.0, 0.7.0 and 0.8.0 (0.1.1 to 0.6.0 checked against the registry's
tag list on 2026-11-23; 0.7.0 and 0.8.0 by their release runs). v0.1.0 never had an image, so 0.1 is tested as v0.1.1. The `update-from` job in `ci.yml` runs one
matrix entry for each of 0.1 to 0.9 with `fail-fast: false`; the older `update` job still tests the newest earlier release. A
new minor needs a new line in the matrix. The `update-from-*` check names are new and are not required checks until the
maintainer makes them so.

What is **not** shown, said plainly:

- The upgrade from 0.1 to 0.7 and the `update` job passed in CI on the 0.8.0 release commit (checked 2026-11-28). The jobs run in CI only:
  `scripts/test-update.sh` was not run on the maintainer's machine, and an old release's own scripts or health check may still need a
  small fix the first time a new minor is added.
- Only the newest patch of each minor is the starting point (0.4.0 is not tried separately from 0.4.1).
- The archive in it holds the demo content, not a large or old one.

### 3. The round trip, in detail

`ExportImportTests` reads an export of this app back as drafts, checks versions 4 to the current one, refuses other
versions and other files, drops a file with a wrong checksum, never looks up a name that climbs out of the folder, copes with an
entry that lies about its size and an `archive.json` that inflates, leaves out rejected, withdrawn and unconsented items, runs
twice without adding anything, and has a test that fails when the exporter gains a property the importer has no decision for.

The limits are stated, not hidden: contributor details and consent are never carried over, so an export read back is not
identical to the source, and everything arrives as a draft. That is the decision in [security.md](security.md) and the
plan, not a gap.

The size of an export an import can read back is limited too: at most 20,000 items, 100,000 files and 8 GB of originals, and a
ZIP file of more than 4 GB is put on the server instead of being sent through a web page. The Export page tells an admin when an
archive is over these limits. Moving a larger archive to another server is what backup and restore are for.

### 7. What no test can show

The browser tests run in Chrome. They do not replace real phones, a screen reader in use, or a person with a slow
connection. [accessibility.md](accessibility.md) says what has and has not been checked; the usability test in
[usability-test.md](usability-test.md) has not been run with a group.

## The privacy review

The agent reviews are run with the `privacy-reviewer` agent against a base ref, as the project rules ask, and the last one before a
tag is dated here. A review looks for what Commonage cannot ship: showing the public something that is not published, leaking an
original file or a contributor's personal details, deleting at once, text that only works in one language, and the security
checks in [security.md](security.md).

**Where the output is kept.** The dated summary on this page is the record: the date, what was reviewed, how many findings
of each kind were open, and what was done. The full text of a review is kept in the description of the pull request it
belongs to, and nowhere with contributor details or real archive material in it: reviews are done on code and on test
data, never on a real archive. A review that would need real material is not run; its findings are written from the code.
A finding is closed by a commit that says so, or is written into [security.md](security.md) as an accepted limit with its reason.

### Review log

| Date | What was reviewed | Result | Open `LEAK` |
|---|---|---|---|
| 2026-11 (M28) | The plan for M28 (before any code) | Fourteen gaps found and folded into the plan ("Changes after the review") | none open in the plan |
| 2026-11 (M28, part 1) | Reading Commonage's own export (the ZIP import): three reviews | Findings were fixed in the same pull request; the decisions on consent and on what arrives are in [security.md](security.md) | none known open; **to be confirmed by the maintainer** |
| 2026-11 (M28, part 2) | The public JSON and Dublin Core tags: one review | Same rules as the link preview; the cache and 404 behaviour are in [security.md](security.md) | none known open; **to be confirmed by the maintainer** |
| before the tag | A final review of the whole tree against `main` | **Not done yet** | open until done |

The two "to be confirmed" rows are written from the milestone's own record and not from the review texts, which are not in this
repository. The maintainer should check them against the pull requests (#72 and #75) before the tag, and date the final review.

## What the maintainer still has to decide or do

1. (Done on 2026-11-23: the support policy is confirmed, newest minor only.)
2. Read the first CI run of the `update-from` matrix, fix what it finds, and decide whether `update-from-*` become required checks.
3. Add a second reviewer of the `release` environment, or someone who takes over (condition 5); see [handover.md](handover.md).
4. Run and date the final privacy review, and confirm the log above.
5. Find a group, and decide when "supported" is announced.
6. (Done with 0.8.0: the README status line says v0.8; with 0.9.0, v0.9; with 0.10.0, v0.10.)
