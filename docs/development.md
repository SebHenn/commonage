# Development

## How it fits together

One ASP.NET Core application with Razor Pages, one PostgreSQL database, and a folder of files. There are no other services, no
queue server and no build step for the front end: pages work without JavaScript, and a little of it makes them better.

| Folder in `src/Commonage.Web` | What is in it |
| --- | --- |
| `Pages` | Every screen. `Pages/Admin` is for curators and needs a login, `Pages/Admin/Users` for admins. Everything else is public. |
| `Domain` | What an archive is made of: items, photos, collections, contributions, dates, rights. No database or web code. |
| `Data` | The database through EF Core, its migrations, and the bin. Query filters keep what is in the bin out of every query. |
| `Search` | Public search and the curators' item list. |
| `Media` | Uploads, the background work on previews, and the only way to a stored file (`MediaEndpoints`). |
| `Contributions` | Contribution links and what protects them from spam. |
| `Identity`, `Security` | Accounts and roles, and security headers. |
| `Audit` | The activity log. An entry is saved together with the change it describes. |
| `Export` | The archive as open files. A test makes every new field a decision: exported, or left out for a reason. |
| `Operations` | Free disk space, the age of backups, the checks behind `/health`, and the archive's name and settings. |
| `Resources` | Translations. English is the key, and every other language has a file here. `SharedResource.resx` is the English base file for translators, written by the tests. |

What is special about it, and easy to break by accident:

- **Only published items are public.** Public pages go through `db.VisibleItems`, and `/media` serves only `db.VisibleMedia`.
- **Originals are private.** Visitors only ever see generated pictures, which carry no EXIF. So GPS positions stay private.
- **A contributor's personal details stay with curators.** They are never on a public page unless a curator chose so, and never in
  the activity log.
- **Nothing is deleted at once.** Items and photos go to the bin for 30 days first.
- **Text is written for any language.** No sentences built from parts, nothing stored in one language that a person sees later.

## Prerequisites

- .NET 10 SDK
- Docker (for PostgreSQL and for the tests)

## Run everything in Docker

```sh
cp .env.example .env    # set your own POSTGRES_PASSWORD
docker compose up --build
```

The app runs at http://localhost:8080. Log in with the `COMMONAGE_ADMIN_EMAIL` and
`COMMONAGE_ADMIN_PASSWORD` from your `.env` (use "Curator login" in the footer).

## Run the app from your IDE

Start only the database:

```sh
docker compose up -d db
```

Store the connection string in [user-secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets).
They live in your user profile, outside the repository:

```sh
dotnet user-secrets --project src/Commonage.Web set "ConnectionStrings:Default" \
  "Host=localhost;Database=commonage;Username=commonage;Password=<your POSTGRES_PASSWORD>"
dotnet user-secrets --project src/Commonage.Web set "InitialAdmin:Email" "admin@example.org"
dotnet user-secrets --project src/Commonage.Web set "InitialAdmin:Password" "<a password of your choice>"
dotnet run --project src/Commonage.Web
```

The database schema is created and upgraded automatically when the app starts. The first
administrator is created from `InitialAdmin:*` only while the archive has no users.

To open a SQL shell: `docker compose exec db psql -U commonage`.

## Uploaded files

Originals and their previews are stored under `Storage:RootPath`. It defaults to
`src/Commonage.Web/App_Data/media` when you run from the IDE (ignored by git) and to the
`media-data` volume in Docker. The directory is never served directly; every file goes through
`Media/MediaEndpoints.cs`, which checks permissions. The per-file limit is
`Uploads:MaxFileSizeMegabytes` (default 200).

Recordings (`Media/AudioTools.cs`) have no pictures: `MediaProcessor` writes a copy without tags under `audio/{StorageId}` by
cutting tags out of the file's structure and copying the sound unchanged (no ffmpeg, which would add about 400 MB to the image).
Only that copy is served to visitors, from `/media/{id}/audio` with range requests. Every query that picks a cover skips
`audio/*` files.

Previews are generated in the background with [NetVips](https://github.com/kleisauke/net-vips)
(libvips). They are rotated upright and contain no EXIF, so GPS coordinates stay in the private
original. `MediaProcessor` works through them one at a time. After the previews it cuts zoom pictures (`TileLayout`, `TileCutter`, `TileQueries`) from the preview or large copy into `tiles/{StorageId}/{generation}/`; the generation only ever grows, so an address is never reused, and `IFileStorage.DeleteFolder` accepts nothing but that folder shape. Tiles are served from `/iiif/3/images/{id}-{generation}/` in `Media/MediaEndpoints.cs`, and only through `IiifTiles.Served` (never from a folder that happens to exist, and never from `TileQueries.ToHaveTiles`, which is for cutting and includes embargoed items); `Search/IiifManifest.cs` lists them for items without a contribution. Nothing a single file does may leave its loop, because an
exception there stops the whole app: any failure marks that file as failed. A file that kills the process leaves no
exception behind, so each attempt is counted in `ProcessingAttempts` before the file is opened, and after three the file
is given up without being opened again. Files come from anyone with a contribution link; `PreviewFailureTests` pins this.

`wwwroot/js/uploads.js` sends curators' photos one per request, so a batch is not limited by the size
of a request and one lost connection does not lose it. A request that accepts `application/json` gets a
short answer for the queue (`UploadReply`); the same form without JavaScript sends all files at once, up
to 1 GB, and gets a page. Sending a file again is safe, because a file with the same SHA-256 is reported
instead of stored unless `addIdentical` is set. `/admin/media/status` tells the page which previews are
done. Contributors never hear about identical files: that would say what the archive holds.

A draft from "Add many photos" has an empty title. Nothing stored says "Untitled", because that would be
in one language and could pass for a real title. `ArchiveItem.ShownTitle` shows it in any language, and
`CanBePublished` is false until there is one.

## Search and dates

Visitors search at `/search`. Filters, sorting and paging are in `Search/ItemSearch.cs`; the date parser
is `Domain/DateRange.cs` and has its own unit tests in `DateRangeTests`.

Search ignores accents by passing documents and search text through the database function `commonage_fold`
(see `Data/AccentFolding.cs`). A migration creates it from built-in PostgreSQL functions; at startup the app
switches it to the `unaccent` extension if the server has it, and logs a warning if not. `AccentFoldingTests`
checks both versions with text in several languages and scripts. The search columns read the text through
`commonage_index_text`, which is `commonage_fold` with the dot, the slash and a hyphen before a digit turned into spaces
(PostgreSQL otherwise keeps "H.Schmidt" or "12.03.1953" as one word that no search can match; `SearchTests` pins it). To see
which search words PostgreSQL makes of a text:

```sh
docker compose exec db psql -U commonage -c "select to_tsvector('simple', commonage_index_text('Die Mühle an der Mühlenstraße'))"
```

## Contributions

Curators create contribution links under "Manage archive" → "Contribution links". The public form is
`Pages/Contribute/Index.cshtml`; what it receives is an item with status `Submitted` plus a `Contribution`
record. Spam protection is in `Contributions/SpamProtection.cs` and configured in the `Contributions`
section (`MinimumFillSeconds`, `MaxSubmissionsPerHour`). The tests switch both off in `CommonageAppFactory`
and test them separately in `ContributionTests`.

With JavaScript, `wwwroot/js/contribute.js` takes over sending, and the page's handler answers it in JSON: a link to the
thanks page, or the mistakes per field. That is why chosen photos survive a mistake. Without JavaScript the same handler
redirects or shows the page again.

- **Sent once.** A form carries a random `SendingKey`. `Contributions/SendingFingerprints.cs` hashes it with what was sent,
  leaving out name and email address, into `Contribution.SendingFingerprint`, which has a unique index. The same form sent
  again gets the first one's reference. Going back and changing something makes a new contribution. If storing a photo fails,
  the fingerprint stays, and sending again finds that contribution and stores the photos still missing on it
  (`StoreMissingFilesAsync`, only while it is a submission), instead of adding a second one. Accepted limits: until the resend arrives, curators see the contribution with fewer photos
  than were sent; and if a curator has already taken it up (it is no longer a submission), the resend is thanked and adds
  nothing, so the missing photos stay missing. Near the daily limit a resend can be refused, because the photos already stored
  count again. Once a request has arrived it is finished regardless
  of the connection, because half a contribution would then be recognised as the whole.
- **Drafts** live in `localStorage` under `commonage-contribution-draft:` plus the path, and only hold title, date and
  description. Expired ones, of any link, are removed when any contribution form opens, so a device that never opens one
  again keeps its draft until the browser's storage is cleared.
- **Pictures from the device** need `img-src blob:`. `SecurityHeaders` allows that on `/contribute` only.

## Beyond the website

`Search/PublicFeeds.cs` has the feed, the sitemap and `LinkPreview`. All of them follow `AllowSearchEngines`. Addresses come from
the request, so behind Caddy they depend on `ASPNETCORE_FORWARDEDHEADERS_ENABLED` in `compose.production.yaml`; `SharingTests`
tries that setting. Text goes into XML through `XmlText`, because one pasted control character would make a whole feed unreadable.
`ArchiveItem.MayTravel` decides what goes along with a link, and it needs the contribution to be loaded.

Stories (`Pages/Stories`, `Search/StoryCards.cs`): public pages start from `db.VisibleStories` and read parts only through
`VisibleStoryBlocks` (`LoadAsync` for the page, `CoversAsync` for the list). `_StoryBody` is shared with the curator preview and
must stay free of ids, anchors and `data-` attributes; a story goes to the bin like an item (`Story.MoveToBin`, `db.BinnedStories`, `ArchiveBin.DeleteStoryAsync`, also used by the purge) and its parts go with it by cascade; `_ItemCard` is the one item card, also used by `_ItemCards`. The link
preview of a story has no image and no item text, and the sitemap has no `lastmod` for stories.

`Search/PublicItemRecord.cs` is what an item says to programs: `/items/{id}.json` and the `DC.*` tags (`Pages/Shared/_DublinCore.cshtml`,
written by the layout when the page set `ViewData["Record"]`). `PublicItemRecord` is an allow-list: add a field there on purpose,
and never serialise `ArchiveItem` or `MediaFile`. It follows the link-preview rules, so description and files go with `MayTravel`,
and files with `MediaLevel.Everything`. The endpoint answers a hidden item with `Results.NotFound()` and nothing else, so the
re-executed error page makes it identical to the page's own 404; it sets `public, max-age=600` and no `ETag` or `Last-Modified`
on the 200 only. The dates stay as written (`DateText`) next to the earliest and latest day.

## Photos of an item

`MediaFile.Position` orders an item's photos, and the first is its cover. Anything that picks or lists photos must order by
`Position` and then `Id`, because a photo back from the bin can share a position. Moving and turning a photo must not save the
item itself: its `Version` changing would make a form that is open say that someone else changed it.

`MediaProcessor` makes the sizes in the background. `Rotation` is what curators asked for and `RenderedRotation` what the stored
files show, and files go on being served until the new ones replace them. The address stays the same, so the `ETag` includes
`RenderedRotation`. A turn that fails is given up, so that no page waits for it. `DerivativeVersion` and `HasLarge` say which sizes
exist. Raising `CurrentDerivativeVersion` makes older files catch up when nothing else is waiting, one pass per start of the app.

A large picture is opened as the picture itself, because the browser's own view already fits and zooms it on every device. That
view styles itself inline, so `/media` and `/admin/media` have their own `PicturePolicy`, with no script at all.

## Import

`Import/` brings a CSV and scans in as drafts. `CsvReader` reads strict UTF-8 (a file in another encoding is refused, never
guessed) with `,`, `;` or tab. `ItemImport.PlanAsync` is the dry run and writes nothing; `RunAsync` creates the items in
batches, clears the change tracker every 100 rows, and stores photos through `MediaUploadService`, the same path as an upload.
Duplicates are found by (collection, title, date) and by the content of a file, so a second run adds nothing. The sheet and ZIP
wait in `import-staging/<id>/` on the media volume until the import or a day; folders to import from are the ones in `import/`,
chosen from a listing and never joined from what a browser sent. A name inside a ZIP is only ever a key into the archive, never
a path. One import runs at a time. A cell starting with `'` before `=`, `+`, `-` or `@` loses it, as exports add it for
spreadsheet safety. The columns are `ItemImport.Columns`; there is no id or status column on purpose.

## Accounts, activity log, export and backups

How these work for the people running an archive is in [operations.md](operations.md). In the code:

- Admin-only pages are protected by the `Administer` policy in `Program.cs` (`/Admin/Users`, `/Admin/Export`,
  `/Admin/Activity`, `/Admin/Settings`, `/Admin/System`). Setup links come from `Identity/Accounts.cs`.
- Every change a curator or admin makes should call `AuditLog.Record` before `SaveChanges`, with a new
  `AuditAction`, its text in `AuditText.Describe` and its kind for the log's filter in `AuditText.KindOf` if needed. A test
  fails if either is missing. Never put contributor details into an entry.
- `Data/ArchiveRetention.cs` deletes old activity log entries and moves rejected and withdrawn contributions to the bin, as
  "Settings" asks, a few times a day in the same background job that empties the bin.
- `/health` runs the checks in `Operations/ArchiveHealthChecks.cs`; the System page shows the same checks. Its answer is one
  word, so visitors learn nothing else, and is kept for a few seconds, because anyone can ask and each look writes a file.
- A new page or address is open to everyone unless `Program.cs` gives its folder a policy or it calls
  `RequireAuthorization`. `EndpointAccessTests` lists what is meant for visitors and fails for anything else that is open.
- `Export/ArchiveExporter.cs` writes the export. If you change its format, raise `ArchiveExporter.Version` and
  update operations.md.
  It reads items 500 at a time and writes `archive.json` and `items.csv` as it goes; keep it that way, nothing may collect
  all items in a list. `ScaleTests` (see the roadmap, M21) times pages and the export with `COMMONAGE_SCALE_ITEMS=50000`.
- `Data/ErasureLedger.cs` keeps the list of removals that a restore must not undo (see operations.md, "Personal data").
  `ErasureLedgerInterceptor` writes to it from any `SaveChanges` that deletes, bins, unbins or withdraws an item, photo, story or
  person, so a new way to remove one of them is noted without a change here; a bulk `ExecuteDelete` or raw SQL would bypass it,
  so do not use them for these tables. `ErasureReplay` runs at startup after the migrations. A new kind of thing that can be
  removed and is shown to visitors belongs in both. The ledger is not part of the database: the export leaves it out on purpose.
- `scripts/backup.sh`, `scripts/restore.sh`, `scripts/update.sh` and their tests are POSIX `sh` and must keep working
  in Git Bash on Windows (`MSYS_NO_PATHCONV=1`, and paths through `cygpath -m` for native programs such as curl).
  Run the restore test with `sh scripts/test-backup-restore.sh`; it uses its own Compose project and ports.

Pages must not contain inline script, inline event handlers (`onclick`) or `style` attributes: the Content Security
Policy in `Security/SecurityHeaders.cs` blocks them, and `SecurityHeaderTests` fails if a page has any. Put behaviour
in `wwwroot/js/site.js` and styles in `wwwroot/css/site.css`. Forms whose action cannot be undone ask first with a
`data-confirm="..."` attribute, so the question can be any text in any language.

## Demo content and production setup

`Demo/DemoContent.cs` fills an empty archive with made-up content when `Demo:Language` is `en` or `de`
(`COMMONAGE_DEMO` in Docker); the pictures are drawn in `Demo/DemoImages.cs`. Keep both languages in step when you
change it. `compose.production.yaml` and `deploy/Caddyfile` are the HTTPS setup from [deployment.md](deployment.md);
to try it locally, set `COMMONAGE_DOMAIN=localhost` (Caddy then uses its own local certificate authority) and use
`;` instead of `:` in `COMPOSE_FILE` on Windows.

## Look and languages

`wwwroot/css/site.css` starts with the design's tokens, on top of Bootstrap's variables, so `/branding.css` can override
them. Use logical properties (`margin-inline-start`, `ms-*`), never left and right, and system fonts only. A new interface
language is its resource file and one line in `SupportedLanguages.cs`, see [translating.md](translating.md#a-new-language).

From M32 ([roadmap.md](roadmap.md)) the screens follow the dev-kit styleguide: its rules for states, accessibility, forms and
wording apply, and `docs/DESIGN.md` (added in M32 part 1) wins over it for every value. Its checker, `uicheck.py`, is not part
of this repository; run it with `--design docs/DESIGN.md` where it is installed.

## Forms

A form with fields starts with `<partial name="_ErrorSummary" />`. `asp-validation-for` and `asp-for` then link messages
and fields by themselves (`Forms/FieldErrors.cs`, `site.js`). Other behaviour is switched on by attributes, handled in
`wwwroot/js/site.js`, because the Content Security Policy forbids inline script:

- `data-confirm`: asks before sending.
- `data-warn-unsaved`: warns before leaving with unsaved changes.
- `data-send-once`: a second click does nothing. For forms that upload, or that would otherwise look like a conflict.
- `data-date-result`: on a date field, says how the date is understood while it is typed.
- `data-choose-text` and `data-none-text`: a file picker in the page's language. Without JavaScript, the browser's own
  control stays.

`contribute.js` only runs on the contribution form, and `uploads.js` only on curators' upload forms.
- `data-required-message`: a required checkbox, which ASP.NET's validation leaves out.

Without JavaScript, `css/nojs.css` shows what would otherwise stay folded away.

## Tests

`dotnet test` runs everything. It needs Docker, for PostgreSQL, and Chrome installed, for the browser tests.

- `tests/Commonage.Tests` drives the app over HTTP. It covers rules and data, and is quick.
- `tests/Commonage.BrowserTests` drives the real app in Chrome with Playwright. It also tries pages from right to left
  and in a made-up language with much longer text. It runs axe on every main page at phone and desktop width, checks for sideways scrolling and anything the browser refused (such as a Content Security Policy
  violation), tests each JavaScript behaviour, and does the main tasks with JavaScript switched off. Add new pages to
  `AccessibilityTests`, and a test for each new behaviour in `wwwroot/js`.
- `scripts/test-backup-restore.sh` and `scripts/test-update.sh` run whole archives in Docker. The second needs ports 80
  and 443 free. `scripts/test-update.sh 0.3` starts from the newest published 0.3.x (without an argument, from the newest earlier
  release), also makes a backup with that release and restores it into the new version at the end. CI runs it for each earlier
  minor in the `update-from` job.

A mutation run on the visibility rules (December 2026: `dotnet stryker` on `Data/Visibility.cs` only, with the tests filtered to
`VisibilityMatrixTests` and `PublicationTests`, about 25 minutes, score 83 %) found one survivor that could expose a name: a person
who is named on no item at all would have been public. `A_person_with_no_item_is_not_public_and_one_with_a_visible_and_a_hidden_item_is`
now pins it. The survivors left alone, all of which fail towards showing less or concern text rather than a private detail: the
embargo day itself is only pinned for items, not for their pictures (`<=` against `<` in `ItemWithMedia` and `Media`); a story whose
only text is white space is not pinned as hidden; and `PersonNotHidden`, used by the export, has no test of its own in that filter.
Run it again with the Stryker config pointed at one file when a rule in that file changes.

Before a release, also check by hand what automated tests cannot judge
([accessibility.md](accessibility.md#before-each-release)).

## Dependency updates

`packages.lock.json` pins every NuGet package by content hash, and CI and the Docker build refuse anything else. After
changing a package reference, run `dotnet restore` and commit the changed lock files. Dependabot updates them by itself.

Dependabot opens update pull requests every Monday. Patch and minor updates, and rebuilt base images with an
unchanged tag, merge by themselves once every required check has passed. Each change to `main` asks Dependabot to
rebase the next waiting update (`.github/workflows/dependabot-auto-merge.yml`), since `main` only accepts pull
requests that are up to date. An update whose checks fail stays open for a maintainer.

**A new major version of `postgres` is not ignored.** `scripts/update.sh` compares the major version of the running
database with the one the new release's `compose.yaml` starts (read from the `image: postgres:<major>` line), and when they
differ it stops the app, backs up, renames the old data in the `db-data` volume (`<major>/docker` to `<major>/kept`: the new
image refuses to start while a folder `/var/lib/postgresql/*/docker` of another major exists, which is why a plain bump
breaks existing archives), starts an empty new database and restores the backup's database into it
(`restore.sh --database-only`); a failed start renames the old data back. A file `.update-in-progress` marks the time in
between, and `update.sh --recover` clears it. `scripts/backup.sh` uses `--no-recreate` so that the backup still reads the
old database. So the Dependabot change to `compose.yaml` is the only change to the scripts and compose files a bump needs, as long as the image keeps this
layout (PostgreSQL 18 and later) and the volume stays mounted at `/var/lib/postgresql`. Besides the pull request itself,
change `postgres:<major>-alpine` in `tests/Commonage.Tests/CommonageAppFactory.cs` and
`tests/Commonage.BrowserTests/BrowserFixture.cs`, which Dependabot does not see. CI job `update` starts the previous
release (PostgreSQL 18 now) and updates to the pull request. It covers: the move to the new major with the data still there;
a failed update going back to the original database (the same cluster comes back); an update killed after the old data
was set aside, the refusal that follows and `--recover`; the old data still being in the volume, and its removal with the
printed command. The `update-from-*` jobs cover the move from each earlier minor. Not covered: a disk too full for the
second copy (the check is only read by hand), a lost connection that is not a kill of the script, and the first major bump
after 19 (20 is untested until it comes; the script reads all numbers from the compose file). Release notes for the release that carries
the bump should say it (see the entry for 19 in `CHANGELOG.md`).

Major updates are never merged automatically. Read the release notes, check in the CI log that all tests ran (a test
runner that finds no tests still succeeds), then merge.

The automation uses the secret `DEPENDABOT_AUTOMERGE_TOKEN`, stored twice under Settings → Secrets and variables:
once under Actions and once under Dependabot. It is a maintainer's fine-grained token for this repository only, with
"Contents" and "Pull requests" set to read and write. GitHub Actions' own token cannot do this job: Dependabot ignores
its commands, and merges made with it do not run the checks on `main`. When the token expires, the workflow shows a
warning on each update and updates are merged by hand until a new token is stored.

## Releasing

1. In a pull request: raise `<Version>` in `Directory.Build.props`, give the `CHANGELOG.md` entry its date, and
   update the version in docs/deployment.md (`git checkout vX.Y.Z`, `COMMONAGE_VERSION`, the `update.sh` examples), the default in
   `compose.production.yaml` and the newest minor in `SUPPORT.md`; add the previous minor to the `update-from` matrix in
   `.github/workflows/ci.yml`. `scripts/check-versions.sh` (the `version-check` job) fails if any of them is missed. Check Bootstrap, jQuery, jQuery Validation and OpenSeadragon in
   `wwwroot/lib` for security releases (Dependabot does not see them). OpenSeadragon stays on 5.0.1 until a newer release
   no longer adds a `<style>` element, which the content security policy refuses (6.x does).
2. After merging, tag the merge commit on `main` and push the tag. Do this soon: bug-fix releases are how security fixes
   reach servers, including rebuilt base images from Dependabot.
   `git tag -a v0.1.1 -m "Commonage 0.1.1" && git push origin v0.1.1`.
3. The Release workflow waits for approval in the `release` environment (Actions tab → the run → "Review
   deployments"). Approving it builds and publishes the images for x86 and ARM, with SBOM and attestation.
4. Create the GitHub release from the CHANGELOG entry (`gh release create v0.1.1 --notes-file ...`).

Release tags cannot be moved or deleted once pushed; a mistake is fixed with the next patch version.

## Database changes

After changing an entity or `CommonageDbContext`, create a migration and commit it:

```sh
dotnet tool restore
dotnet ef migrations add <DescriptiveName> --project src/Commonage.Web --output-dir Data/Migrations
```

## Translations

UI text is written in English and used as the key, for example `@T["Save"]` in a page. German
translations live in `src/Commonage.Web/Resources/SharedResource.de.resx`. Text without a
translation is shown in English, so add the German entry whenever you add new UI text.

`TranslationTests` reads every text from the code: `T[...]`, `localizer[...]`, `.Plural(...)` and the `Name` and
`ErrorMessage` of attributes. Only a written-out text is found, so look one up with its words, not through a variable. The
tests fail when a language the interface offers lacks a text, when a translation is left over, empty or loses a `{0}`, and when
a count lacks a form its language needs.

They also keep `Resources/SharedResource.resx` up to date: the English base file that translators in Weblate work from. It
is not built into the application. After changing text, write it again and commit it:

```bash
UPDATE_TRANSLATION_BASE=1 dotnet test tests/Commonage.Tests --filter TranslationTests
```

A count in a sentence is written in ICU MessageFormat, so that every language can give it the right form:
`T.Plural("Up to {0, plural, one {# photo} other {# photos}}.", count)`. Label form, `Photos: {0}`, needs none.
[translating.md](translating.md) has the rest: Weblate, plurals and adding a language.

Dates are read in the archive's languages (`DateLanguages.Current`, set for each request) through `DateVocabulary`. Stored
dates are only days, so a new language never changes what is stored. `DateRangeBeforeM17` in the tests is the reader as it was
before languages came in, kept so that a test can check every date it accepted still means the same.

## Secrets and private data

This repository is going to be public. Never commit:

- passwords, API keys, tokens, connection strings with credentials, certificates (`.pfx`, `.pem`, `.key`)
- `.env` files (only `.env.example` with placeholder values belongs in git)
- real archive material: uploads, database dumps, backups, or anyone's personal data
- demo content you do not have the right to publish

Local configuration goes in user-secrets or `.env`, both ignored by git. CI scans the full history
with [gitleaks](https://github.com/gitleaks/gitleaks) on every push. To run the same scan locally:

```sh
docker run --rm -v "$PWD:/repo" ghcr.io/gitleaks/gitleaks:v8.24.2 git /repo --verbose --redact
```

If a secret is ever committed, deleting it in a new commit is not enough. Revoke or rotate it
first, then remove it from the history.
