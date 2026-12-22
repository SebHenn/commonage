# Plan for M31: IIIF manifests, static tiles and a zoom viewer

Status: **planned on 2026-11-28, privacy review folded in** (see "Decisions" and "Changes after the privacy review"). Three parts, in this order, each its own pull request. Every part ships behind a setting that is **off by
default**, so a release between parts changes nothing for visitors. The `privacy-reviewer` agent reviews this plan and runs again
after each part. Run `/gate` before each push and `/walkthrough` for the item page. Commit subjects follow `M31, first part: ...`.
Claims not checked in the code are marked *to verify*.

## What is wanted

Other archives, researchers and their tools (Mirador, Universal Viewer, Tropy, Omeka, IIIF aggregators) can open a published
item of a Commonage archive in their own viewer and zoom into its photos, without anyone running a second service. Visitors on
the archive's own site get a zoom view that loads only the part of the photo they look at, which matters on a phone. Roadmap
"Later", item 1: "IIIF manifests with static tiles and a vendored viewer, once alt text and rights exist". Both exist:
`MediaFile.AltText` and `ArchiveItem.RightsUri` with `ArchiveSettings.DefaultRightsUri` and `RightsOptions`.

What exists today and is kept: every photo has a `preview` (1600 px), `card`, `thumbnail` and, when `ArchiveSettings.LargePhotos`
is on and the photo is big enough (`HasLarge`), a `large` copy of about 3000 px, all made by `MediaProcessor` with NetVips,
rotated and stripped of EXIF and GPS. The item page links the large copy as "Open at full size", and the browser's own view
already zooms it without script.

Kept out on purpose: a dynamic image server (roadmap "Not planned"), anything above the size visitors already get, IIIF
Collections for collections, stories or people, IIIF Auth, the Search and Change Discovery APIs, annotations by visitors, ranges
and structures, PDFs and recordings as canvases, links to third-party viewers, and any script or style from a CDN.

## The rule, stated once

**IIIF shows nothing a visitor cannot already get from `/media`, and only at a size `/media` already serves.** A manifest exists
only for an item in `db.VisibleItems` with `MediaLevel.Everything`, **`Contribution == null` (a curator-created item)**, the
setting `OfferIiif` on, and at least one photo (not a recording, not a PDF) in `db.VisibleMedia` with `Status == Ready` whose
tiles are current. **`MayTravel` is only the consent for link previews and feeds; it is not consent for other viewers, so it does
not open a manifest.** Photos sent in by visitors (items with a `Contribution`) are not offered to other viewers: no manifest, no
CORS header on `info.json` or tiles, no link, no sitemap hint. They get the zoom on the archive's own pages only. A tile or
`info.json` exists only for a photo that passes the `/media` check (`VisibleMedia`, Ready, not audio, not PDF) with current tiles
and the setting on. Every other case answers the **same 404** as an unknown address.

Two rules, kept apart on purpose: **what is cut** (tiles exist for photos of items that are published or embargoed with
`MediaLevel.Everything`, contributor items included, so their own-site zoom works) and **what is offered to others** (manifest,
CORS, link: `Contribution == null` only).

**The trap:** `Contribution` is a navigation property, and `MayTravel` on a `Contribution` that was not loaded is `true`. The
eligibility check is therefore computed **in SQL** (`f.ArchiveItem.Contribution == null` inside the query) or with an explicit
`Include`; it is never read off an entity that may not have loaded it.

"Current tiles" means: `TilesPresent`, `TileSource` equals what `/media` would give today (`Large` when
`profile.LargePhotos && file.HasLarge`, else `Preview`), `TileRotation == RenderedRotation`, `!IsBeingTurned`, and
`TileSourceVersion` equals the **tile-source version** of the file (below). This is checked **on every request**, never cached,
so switching `LargePhotos` off or turning a photo stops the old tiles at once.

The rule lives in one method, `IiifTiles.IsCurrent(MediaFile file, ArchiveIdentity identity)` in `Media/IiifTiles.cs`, called by
the image routes, the manifest and the item page. The visibility part is never re-written: it is `db.VisibleItems` and
`db.VisibleMedia` as for `/media` and `/items/{id}.json`.

## What is served

### Image API 3.0, level 0, static tiles

- **Source.** The tiles are cut from **the largest picture visitors already get**: `large/{StorageId:N}.jpg` when
  `LargePhotos && HasLarge`, else `previews/{StorageId:N}.jpg`. Both are our own rotated JPEGs without metadata. **The tiler
  never opens the original**, so it never decodes a stranger's file; that stays with `ProcessAsync`. Anything bigger than
  3000 px would need the original and is a follow-up with its own review.
- **Tiles.** 512 × 512, JPEG quality 85, `keep: ForeignKeep.None`. Scale factors are powers of two up to the first that fits
  the whole picture into one tile: `[1, 2, 4, 8]` for 3000 px, `[1, 2, 4]` for 1600 px. A level's size is
  `ceil(W / s) × ceil(H / s)`. A 3000 × 2250 photo gives 30 + 9 + 4 + 1 = **44 tiles**, a 1600 × 1200 one 12 + 4 + 1 = 17.
- **Sources of 512 px or less on both sides get no tiles and no Zoom button** (the picture already fits one tile).
- **Cut with our own NetVips code** (`Image.NewFromStream` on `IFileStorage.OpenRead`, then `CopyMemory` before the crops so the
  stream is read once and the crops do not seek; never `NewFromFile`; `Resize` by halves level from level, `Crop`,
  `JpegsaveStream`), not
  `dzsave --layout iiif3`: our code writes through `IFileStorage` (temporary file, then move), names files our way, and does not
  depend on the `dzsave` support of the bundled libvips in NetVips.Native 8.18.7 (*to verify* whether it has it at all).
- **`info.json`** is written per request from the database, not stored: `@context` `http://iiif.io/api/image/3/context.json`,
  `id`, `type: ImageService3`, `protocol: http://iiif.io/api/image`, `profile: level0`, `width`/`height` of the source,
  `sizes` (the top level, the preview size when the source is `large`, and the full size), `tiles: [{ width: 512,
  scaleFactors: [...] }]`, `preferredFormats: ["jpg"]`. `extraFeatures` stays empty: no rotation, no other quality or format.
- **Accepted requests** (anything else is the 404):
  - `{x},{y},{w},{h}/{sw},{sh}/0/default.jpg`, where the region is exactly one tile of the grid of one scale factor and the size
    is exactly that tile's size at that level; `{sw},` (width only) is accepted for the same tile, because viewers differ
    (*to verify* which form OpenSeadragon 5 asks for).
  - `full/max/0/default.jpg` and `full/{w},{h}/0/default.jpg` for each entry in `sizes`. The full size serves the source file
    itself; the preview size serves `previews/`; the top level serves its one tile.
  - Numbers are ASCII digits only, without signs or spaces (`int.TryParse` with `NumberStyles.None` and
    `CultureInfo.InvariantCulture`), **no leading zero unless the number is exactly `0`**, at most 5 digits. The edge-tile
    rounding (the last tile of a row is smaller, and its size is rounded) is tested against what OpenSeadragon actually asks for.
  - `GET /iiif/3/images/{id}-{gen}` (the bare service) answers `303 See Other` with a **relative** `Location` (`info.json`), only
    when that would be served.

**Cost on a Raspberry Pi** (*to verify* in `ScaleTests` on ARM): cutting one 3000 px photo is one decode of about 20 MB of pixels
and 44 small encodes, estimated at 1 s on a Pi 4 and 0.3 s on a desktop; 10,000 photos take about three hours, one at a time, at
the lowest priority. Disk: about 1.4 to 1.6 times the source, about 2 MB per photo, **about 20 GB per 10,000 photos** with large
photos on and about 5 GB with them off. Serving is a file read with no decoding, cheaper than any `/media` request.

### Presentation API 3.0 manifest

One manifest per item at `/iiif/3/items/{id}/manifest`, built per request from `PublicItemRecord` (the allow-list) and a new
allow-list record for the canvases (below). No IIIF Collection: collections, stories and people are a follow-up together with an
OAI-PMH or Change Discovery feed, which is what aggregators would use to find manifests in the first place.

Decided against: a `sizes`-only image service with no tiles (no disk, but a phone loads the whole 3000 px picture to zoom into a
corner, and other viewers cannot tile); `dzsave`; storing `info.json` and manifests as files (they would go stale when an item is
unpublished or embargoed).

## Tiles pipeline and data model

Migration `AddIiifTiles`. Columns on `MediaFile`, not a table of their own: tiles belong to exactly one file, and the query filter
of `MediaFile` (`DeletedAt == null && ArchiveItem.DeletedAt == null`) then covers them without anything new.

| Column | Type | Meaning |
|---|---|---|
| TileGeneration | int, default 0 | **Monotonic: raised by one with every cut and never reset**, not even when tiles are switched off or lost; part of the public address and the storage key. A generation number is never served with two different bodies |
| TilesPresent | bool, default false | Whether the folder of `TileGeneration` holds a complete set. Switching off, a missing file or a purge sets it false; the generation stays |
| TileSource | int (`TileSource`: `None`, `Preview`, `Large`) | Which copy the tiles were cut from |
| TileWidth, TileHeight | int? | The source's size in pixels, read from its header at the cut (the large copy's size is stored nowhere today) |
| TileRotation | int | `RenderedRotation` at the cut |
| TileSourceVersion | int | A **separate tile-source version**: bumped only when preview or large is re-rendered in a way that changes their pixels, and compared only against the version that last changed preview/large. An unrelated `DerivativeVersion` bump (card, thumbnail) does not switch off all zoom |
| TileAttempts | int, default 0 | Counted **before** the source is opened; `MaxTileAttempts = 3` |

`ArchiveSettings.OfferIiif` (bool, default `false`), on `/Admin/Settings` (admins only) as "Zoomable photos and IIIF: let visitors
zoom into photos, and let other archives and research tools show published items in their own viewers", with a line on disk use
and these help lines: "Photos sent in by visitors are not offered to other viewers." "Switching IIIF on lets other websites copy
published photos. Taking an item down stops new copies, not old ones." "Only for archives that are public on the internet: the
pictures can be read by any website a visitor opens, also from inside a private network." Each with its German entry.

**Storage keys** `tiles/{StorageId:N}/{generation}/{s}-{col}-{row}.jpg`. `MediaFile.TileFolder(generation)` gives the prefix.
`IFileStorage` gets `DeleteFolder(string prefix)`; `LocalFileStorage.Resolve` already refuses keys outside the root, and the new
method accepts **only** a prefix matching `^tiles/[0-9a-f]{32}(/[0-9]+)?/?$`, and after `Path.GetFullPath` only a strict child of
`<root>/tiles` (never `tiles/` itself, never a path that resolves elsewhere, a symlink out of the root included). `StoredKeys()`
stays as it is; the purge adds the folder.

**The ETag** of every tile, `full` and `info.json` answer includes the source kind and `TileSourceVersion`, so the same address
never serves two different bodies and a cached 304 is never wrong after a switch of `LargePhotos`.

**The loop.** No second `BackgroundService`: `MediaProcessor` gets a third step after "dequeue" and "upgrade older previews":
`NextToTileAsync(lastTiled)`, a cursor like `NextToUpgradeAsync`, picking the next Ready, non-audio, non-PDF photo whose tiles are
not current, `TileAttempts < 3`, in `Id` order. One cut at a time; new uploads and turned photos are always done first.

**Which photos are cut.** Only photos of items that are **published or embargoed** (`PublicFrom` in the future) with
`MediaLevel.Everything`, larger than 512 px. Contributor items are cut too, so their own-site zoom works; drafts, waiting,
rejected and withdrawn items, `RecordOnly` items, and recordings and PDFs get no tiles. (Manifest and CORS still need
`Contribution == null`; see the rule.) Test 19 checks this.

1. Skip and wait when `OfferIiif` is off, or when `ArchiveHealth.IsLowOnSpace` (below `Uploads__WarnFreeMegabytes`, 5 GB by
   default): tiles never push an archive towards refusing uploads at 1 GB. The System page says it is paused and why.
2. `TileAttempts++`, `SaveChanges`, then open the source. A source over the size limit (`LargeSize` plus a margin, 4000 px per side)
   is refused without decoding.
3. Cut all levels into generation `g + 1`, through `IFileStorage.SaveAsync`. If the cut fails, the half-written folder `g + 1` is
   deleted in the `catch`.
4. Save `TileGeneration = g + 1`, `TilesPresent = true`, the source, size, rotation, tile-source version and `TileAttempts = 0` in
   one `SaveChanges`. The item is never saved, and `Position` is never touched. The `SaveChanges` and the `DeleteFolder(g + 1)`
   after a failure are wrapped in a `catch` of `DbUpdateException` (concurrency included): the photo may have been purged during
   the cut, and then the folder must not stay behind.
5. Delete the folder of generation `g`. A crash between 3 and 5 leaves a folder that the next cut overwrites or a start-up sweep
   removes (folders under `tiles/{StorageId:N}/` other than the current generation).

Failure counting: `VipsException`, `InvalidDataException` (a source that breaks the decoder) and a missing source file
(`FileNotFoundException`, `DirectoryNotFoundException`) count as attempts and are caught per photo. Real disk faults (disk full,
permissions, other `IOException`) **pause cutting and do not count as attempts**; the System page says so. `TileAttempts` is reset to 0 after a success for that photo. The loop's existing catch-all
with its five-second rest stays. After three counted attempts the photo is left without tiles and counted on the System page.

**Switching.** On: the Settings page calls `MediaProcessingQueue.LookThroughOlderFilesAgain()` (as it does for `LargePhotos`
today, `Pages/Admin/Settings.cshtml.cs:262`), **also when `OfferIiif` goes off** and **whenever `LargePhotos` changes**, and
`lastTiled` is reset together with `lastUpgraded` (`MediaProcessing.cs` about lines 63 and 64). Off: all IIIF addresses answer 404
at once (the setting is read per request through the cached `ArchiveProfile`, which the Settings page `Forget`s; *to verify*), and
the loop deletes the tile folders one photo at a time and sets `TilesPresent = false` (`TileGeneration` stays). Changing
`LargePhotos` makes every tile set not current, so they stop at once and are re-cut.

**Turning and moving.** Turning a photo makes its tiles not current (rotation differs); the canvas leaves the manifest and the
zoom button leaves the page until the new generation is cut, usually within seconds. Moving a photo changes only the order of the
canvases; tiles are not touched.

**Missing files.** After a restore without tiles (see backups), a start-up sweep checks the top tile of every tiled photo with
`IFileStorage.Exists` and sets `TilesPresent = false` where it is missing. The same sweep removes `tiles/{guid}/` folders whose
guid matches no `MediaFile.StorageId` (left by a purge during a cut). The sweep runs **inside the loop's try/catch**, not next to
`RequeueUnfinishedAsync`, so nothing can throw out of it and stop the app. A tile request whose file is missing answers the 404.

## Addresses and serving

**Part 2 serves only through `db.VisibleMedia` (`Visibility.Media`) plus `TilesPresent` plus the freshness check
(`TileQueries.HaveCurrentTiles`).** It never trusts that a folder exists, and never starts from `TileQueries.ToHaveTiles`, which is
for cutting only and includes embargoed items on purpose. Tiles of items that stopped being public (unpublished, withdrawn,
embargoed, in the bin, `RecordOnly`) stay on disk until a purge, switching off or the sweep, and must never be served.
After a database restore generation numbers can repeat, so tiles use a short `max-age` (600), never `immutable`, and the ETag
includes a value that changes on every cut: `MediaFile.TilesCutAt` (UTC ticks, set with each cut). That column is added to the
part 2 migration and to the `ExportTests` left-out list.

| Address | What | Code |
|---|---|---|
| `/iiif/3/images/{id:int}-{gen:int}/info.json` | Image service description | `Media/MediaEndpoints.cs`, `MapIiifImages` |
| `/iiif/3/images/{id:int}-{gen:int}/{region}/{size}/0/default.jpg` | A tile or a whole size | same |
| `/iiif/3/images/{id:int}-{gen:int}` | 303 to `info.json` | same |
| `/iiif/3/items/{id:int}/manifest` | The manifest | `Search/IiifManifest.cs`, `MapIiifManifests` |

- **The image routes go into `Media/MediaEndpoints.cs`**, so "the only way to a stored file is `Media/MediaEndpoints.cs`" stays
  true word for word. They share its `db.VisibleMedia` lookup. The manifest serves no file and sits beside `PublicItemJson`.
- `{gen}` must equal the current `TileGeneration`; an old generation is the 404, so cached copies of different turns never mix.
- `{id}` is the media id already public in `/media/{id}/...`. `StorageId` never appears in an IIIF address or header.
- Content types: `application/ld+json;profile="http://iiif.io/api/presentation/3/context.json"` for the manifest,
  `application/ld+json;profile="http://iiif.io/api/image/3/context.json"` for `info.json`, `image/jpeg` for pictures.
- Ids are absolute and built from `context.Request.BaseAddress()`, as the JSON and the sitemap are (forwarded headers when
  `ASPNETCORE_FORWARDEDHEADERS_ENABLED`). A configured base address was decided against: one more setting to get wrong.
- Canvas, annotation page and annotation ids are fragments of the manifest address (`#canvas-{mediaId}`, `#page-{mediaId}`,
  `#image-{mediaId}`), so no further address exists that could answer differently (*to verify* that Mirador and OpenSeadragon
  accept fragment ids).
- `EndpointAccessTests` lists the four patterns as meant for visitors.

## Manifest content

Made by `IiifManifest.From(PublicItemRecord record, IReadOnlyList<IiifCanvas> canvases, ArchiveIdentity identity, string base,
IStringLocalizerFactory localizers)`. `IiifCanvas(int MediaId, int Generation, int Width, int Height, string? AltText, string?
Caption)` is built from the visible files and has no other field. Nothing is read from the entity directly. Only items with
`Contribution == null` reach the builder (see the rule).

| Property | Value |
|---|---|
| `label` | The title in the material language (`identity.MaterialLanguage`, `"none"` when null); an untitled item gets the "untitled" text per interface language from the archive's own texts (`ArchiveTexts`) or in one fixed language, never from `CurrentUICulture` (the answer sits on a cached address) |
| `summary` | `record.Description` (already absent when the item may not travel, but such an item has no manifest anyway) |
| `metadata` | Date (`DateText`), Collection, Credit, Subjects, People (only persons who have died, by name, from `VisiblePeople.DeceasedOfItemAsync`, no dates; a test checks that `Tags` cannot hold person kinds), "May I reuse this?" (the rights label). Labels in every interface language, values in the material language; the rights label in every interface language |
| `rights` | **Only the `RightsUri` set on the item itself, never `DefaultRightsUri`** (the label in `metadata` may show the default), and only when it is one of the `RightsOptions` addresses. IIIF requires `http://creativecommons.org/...` forms, so https Creative Commons and CC0 addresses are mapped to them; rightsstatements.org addresses are already `http://`. Otherwise left out |
| `requiredStatement` | Label "Credit", value `record.Credit`; without a credit, label "From", value the archive's name. Language lists as for `label`: per language from `ArchiveTexts`, or one fixed language, never `CurrentUICulture` |
| `provider` | The archive's name and its start page as `homepage`; `label` by the same rule as `label` above |
| `homepage` | `/items/{id}`, `text/html`, with `language` the material language |
| `seeAlso` | `/items/{id}.json`, `Dataset`, `application/json` |
| `thumbnail` | `/media/{first photo}/thumbnail`, `image/jpeg` |
| `items` | One canvas per `IiifCanvas`, by `Position` then `Id`; `width`/`height` the tile source size; `label` the caption, else "Photo {0} of {1}" in every interface language; `summary` the alt text (*to verify* against the IIIF accessibility guidance whether a dedicated property exists by then); `thumbnail` `/media/{id}/thumbnail`; one painting annotation whose body is `full/max` with the image service (`ImageService3`, `level0`) |

**Never in a manifest:** reference number, original location, received from, received on, internal notes, rights holder, the
contributor (even when `ShowName` is ticked; only `Credit` carries a name a curator chose), visitor notes, `navDate`, any time of
an edit, recordings, PDFs, people who may be living, `DefaultRightsUri` as `rights`. A test (8) checks this field by field.

## CORS, caching and robots

- **CORS:** `Access-Control-Allow-Origin: *` on the 200 answers of manifests, and of `info.json` and pictures **only of items with
  `Contribution == null`** (curator-created). **No** CORS header on photos of contributor items (their zoom works on our own page
  only) and none on any 404. No credentials, no `Vary: Origin`, **no `OPTIONS` route**: every request is a simple `GET`, and a
  Private Network Access preflight then fails, which helps. The header is set **before** the entity-tag result is returned, so a
  `304` carries it too, and only for eligible items.
- **No CORS is not access control.** The same pictures are still served to anyone by `/media`; the header only decides whether
  other sites' scripts may read them. Known limit, said in `docs/security.md`: `*` lets a website visited from inside a private
  network read published pictures. The setting is advised only for archives that are public on the internet.
- **Caching:** `Cache-Control: public, max-age=600` everywhere, as `/media` and the JSON. Pictures and `info.json` get
  `ETag: "t{id}-{gen}-{s}-{col}-{row}"` (or `-full`, `-info`) and no `Last-Modified`; the manifest gets neither, as
  `/items/{id}.json`, because an edit time could be one made during an embargo. A cached copy may outlive unpublishing by up to
  ten minutes, the same accepted limit as `/media`.
- **Robots:** `X-Robots-Tag: noindex` on every `/iiif` answer, always; `robots.txt` gains `Disallow: /iiif` (`Operations/Branding.cs`).
  Search engines index the item page, not its parts.
- **Headers:** the `/iiif` answers get the `PicturePolicy` CSP of `/media` (`Security/SecurityHeaders.cs`) and the usual headers
  for all answers. No `Cross-Origin-Resource-Policy` is sent (none is today); *to verify* that `Cross-Origin-Opener-Policy` and
  `X-Frame-Options` do not get in the way of cross-origin `fetch` from another viewer (they should not).

## Viewer

*Part 3 used OpenSeadragon 5.0.1: 6.x (6.1.1 checked) creates a `<style>` element, which `style-src 'self'` refuses.*

- **OpenSeadragon** (BSD-3-Clause, fits AGPL-3.0), vendored at `wwwroot/lib/openseadragon/` with its `LICENSE` and one exact
  version (5.0.1 or the newest 5.x at the time of part 3, *to verify*), added to the hand check of `wwwroot/lib` in
  `docs/development.md` "Releasing", step 1. About 60 to 70 KB gzipped (*to verify*). No control images: our own buttons.
- **Loaded only when asked.** Each zoomable figure gets `<button type="button" hidden data-zoom="{info.json}"
  data-zoom-label="{alt}">Zoom</button>`; `site.js` shows the button and, on the first press, adds `/lib/openseadragon/
  openseadragon.min.js` and `/js/zoom.js` as script elements (allowed by `script-src 'self'`). A page without a press loads
  nothing new.
- **The view** is a `<dialog>` (modal, Escape closes, focus returns to the button) with the OpenSeadragon area as `role="img"` and
  `aria-label` the alt text, and our buttons "Zoom in", "Zoom out", "Whole photo" and "Close" (`showNavigationControl: false`).
  Keyboard: our buttons, plus OpenSeadragon's own keys on its focused area (*to verify* it can take focus and that its keys do not
  catch Tab). Phone: pinch and drag; the dialog fills the screen below 576 px. Logical properties only; the button row follows the
  page direction in RTL.
- **CSP:** OpenSeadragon sets styles through `element.style`, which `style-src 'self'` allows, but any `setAttribute("style")`
  or injected `<style>` would be a violation (*to verify* by the browser tests' CSP check, which fails on any violation). If it
  needs anything beyond that, part 3 stops and comes back to this plan; the CSP is not loosened.
- **Without JavaScript** nothing changes: the picture, and "Open at full size" where there is a large copy.
- **For other tools:** below the photos, "IIIF manifest" links to `/iiif/3/items/{id}/manifest`, and the head has
  `<link rel="alternate" type="application/ld+json;profile=&quot;http://iiif.io/api/presentation/3/context.json&quot;" href="...">`,
  both only when the manifest exists (the same `IiifTiles.IsCurrent` and `MayTravel` check). No link to any viewer elsewhere.

Decided against: **Mirador** and **Universal Viewer** (React and CSS-in-JS that inject `<style>` elements, about 1 MB and more, and
the Universal Viewer frames itself; *to verify* in detail, but each would need the CSP loosened); a viewer from a CDN.

## Privacy rules in detail

| Case | Manifest | `info.json`, tiles, `full` | Zoom on the page |
|---|---|---|---|
| Published, curator-created (`Contribution == null`), `Everything`, photo Ready with current tiles, `OfferIiif` on | 200, with CORS | 200, with CORS | Yes |
| Same, but the item came from a contributor (`Contribution != null`), whatever its `MayTravel` | 404 | 200, **no** CORS | Yes |
| `RecordOnly` | 404 | 404 | No (no photos shown) |
| Draft, waiting, rejected, withdrawn, embargoed (`PublicFrom > today`), item or photo in the bin | 404 | 404 | No page |
| Photo not Ready, failed, being turned, or tiles not current | Canvas left out; 404 if none is left | 404 | No button for that photo |
| Recording or PDF | Not a canvas | 404 | No |
| `OfferIiif` off, unknown id, old generation, malformed address | 404 | 404 | No |
| `LargePhotos` off | Canvases sized as the preview once re-cut | Large tiles 404 at once | Preview-sized zoom once re-cut |

- Rights do not gate the manifest: a photo visitors may look at may be shown by another viewer; `rights` and the rights label
  travel with it, as the item page says. Copies made elsewhere of a manifest outlive unpublishing (the pictures stop being served
  after at most ten minutes); this is the accepted limit of every public page and is said in `docs/security.md`.
- The embargo is read with `db.Today` from the injected `TimeProvider`; the manifest appears on the first day, without a
  `Last-Modified` that would give the time of an edit.
- Captions and alt text are what the item page shows for these photos; nothing a page hides goes into a canvas.

## Bin, audit, settings, roles

- **Bin:** a binned item or photo leaves `VisibleMedia` through the query filter, so all IIIF addresses are 404 at once. Tiles stay
  on disk for the 30 days, so a restore needs no re-cut. The purge (`MediaUploadService.DeleteAsync`, called by
  `ArchiveBin.DeleteItemAsync` and `DeletePhotoAsync`) also calls `storage.DeleteFolder($"tiles/{StorageId:N}/")`. *To verify* that
  the retention purge of rejected items goes the same way. A purge during a cut is covered by the tiler's `catch` and the
  start-up sweep (see the loop).
- **Audit:** the setting is on `/Admin/Settings`, which already records `AuditAction.SettingsChanged`; no new action for it. The
  System page's "Try the failed ones again" for tiles records a new `AuditAction.TilesRetried`: `AuditText.Describe` "Asked for
  failed zoom pictures to be made again", `AuditText.KindOf` `AuditKind.Photos`, before `SaveChanges`. No item title, no person.
- **Roles:** the setting and the retry are admin only (`Administer`). Helpers and curators see nothing new except the zoom in the
  item preview (*to verify* whether the preview under `/admin/media` should zoom; decided: **no** in M31, the preview keeps the
  plain picture, so no staff address serves tiles).
- **System page** (`/Admin/System`, "Previews" section): "Zoom pictures: N of M photos ready", how many could not be made, whether
  cutting is paused for disk space or because the setting is off, and the disk the tiles use (summed from a count of tiles times
  an average, *to verify* whether a folder size is cheap enough on a Pi instead). `StorageBytes` (the existing measure) either
  counts the tiles or skips the `tiles` folder; decided in part 1 and stated on the System page, so the two numbers never
  disagree.

## Export, backup and operations

- **Export:** the tile columns are left out as made anew: `ExportTests.Every_field_is_exported_or_left_out_on_purpose` gets
  `TileGeneration, TilesPresent, TileSource, TileWidth, TileHeight, TileRotation, TileSourceVersion, TileAttempts: zoom pictures
  are made anew` in the `MediaFile` row. **Only properties count in that list** (a const or a method such as `MaxTileAttempts` or
  `TileFolder` does not need an entry and must not be listed); any computed property added to `MediaFile` needs an entry. The
  setting is exported as `offerIiif` in `settings` and dropped on import with the other settings (`ExportReading.Fields`,
  `ExportSettings`, "OtherArchive"). Tile files never go into an export.
- **Version:** earlier settings fields (for example `acceptVisitorNotes`) were added without a version line, so
  `ArchiveExporter.Version` **stays 10**; `offerIiif` is listed in the settings list in `docs/operations.md`.
- **Backups:** `scripts/backup.sh` excludes the tiles: `tar -C /app/App_Data -cf - --exclude=media/tiles media` (*to verify* the
  storage root is `App_Data/media` and that the tar in the container supports `--exclude`). The pre-update size check in
  `scripts/update.sh` (about lines 419 to 424) excludes `media/tiles` as well, so the estimate matches the backup. A restore
  brings no tiles; the start-up sweep re-cuts them. The script test checks that a backup holds no `media/tiles/` and that a restored archive serves zoom again
  after the re-cut. Backups stay as small as today, which matters on a Pi with a USB disk.
- **`docs/operations.md`:** the setting and what it costs (disk per 10,000 photos, time on a Pi), the System page lines, "tiles are
  not in backups and are made again after a restore", the pause below `Uploads__WarnFreeMegabytes`, and how to free the disk
  (switch the setting off).

## Languages

New interface text, each with its German entry in `SharedResource.de.resx` and the base file rewritten: "Zoom", "Zoom in", "Zoom
out", "Whole photo", "Close", "IIIF manifest", the setting's label and its help lines (see the Settings paragraph), the System page lines with
`T.Plural("{0, plural, one {# photo} other {# photos}} ready for zoom", n)` and the failure and pause lines, "Try the failed ones
again", the `TilesRetried` text, and the manifest labels ("Date", "Collection", "Credit", "Subjects", "People", "May I reuse
this?", "From", "Photo {0} of {1}"), which already exist where the item page uses them (*to verify* each one).

Manifest language maps hold the interface texts **in every supported interface language** (one `IStringLocalizer` per culture
from `IStringLocalizerFactory`, *to verify* the cleanest way without changing the request culture) and the archive's own texts
under the material language or `"none"`. No sentence is put together from parts. Titles and captions in any script pass through
`System.Text.Json` with `JavaScriptEncoder.Create(UnicodeRanges.All)`, as `PublicItemJson` does.

## Tests

1. `TileLayoutTests` (no Docker): scale factors, level sizes and tile grids for 1 × 1, 511, 512, 513, 1600 × 1200, 3000 × 2250,
   2250 × 3000 and 3000 × 1; the accepted region and size strings for each, and refusal of off-grid regions, wrong sizes,
   `-1`, `01`, `+5`, spaces, Arabic-Indic and full-width digits, 6-digit numbers, `pct:`, `!w,h`, `^`, rotation 90, `gray`, `png`.
2. `IiifVisibilityMatrixTests`: item status (draft, waiting, published, rejected, withdrawn, embargoed today and tomorrow with a
   fake `TimeProvider`, item in the bin, photo in the bin) × `MediaLevel` × curator-created or contributor item (and `MayTravel`) × photo state (Ready, failed, being turned,
   tiles not current) × `OfferIiif`, for the manifest, `info.json`, a tile of each level and `full/max`, against the table above.
3. `IiifNotFoundTests`: every 404 of test 2, an unknown id, an old generation and malformed addresses are byte-identical to the
   404 of `/iiif/3/items/999999/manifest`: status, body, `Content-Length`, `Content-Type`, `Cache-Control`, `Set-Cookie`, no CORS.
4. No metadata: every tile and `full` is decoded with NetVips and has no EXIF, XMP, IPTC or ICC field; the test photo carries GPS.
5. Size: no tile, `full` or `info.json` size exceeds what `/media` serves for that photo; with `LargePhotos` off the large-sized
   tiles are 404 at once and re-cut at preview size.
6. Turning gives a new generation, the old one is 404 and its folder is gone; moving a photo reorders canvases and leaves
   `TileGeneration` and the item's `UpdatedAt` unchanged.
7. Bin and purge: binned answers 404, restoring serves the same generation, the purge removes `tiles/{StorageId:N}/`.
8. Manifest shape: `@context`, `id`, `type`, `label`, `items`, canvas `width`/`height`, annotation `motivation: painting`, service
   `type`/`profile`, language maps, `rights` only for known addresses and **only from the item's own `RightsUri`** (an item with
   only `DefaultRightsUri` has no `rights`), https CC and CC0 mapped to `http://creativecommons.org/...`; and the **never** list,
   by putting unique strings into each private field (reference number, notes, rights holder, contributor with `ShowName` on, a
   living person) and checking the manifest text holds none of them.
9. CORS and eligibility: present on 200s of items with `Contribution == null`, absent on contributor items (one with
   `ConsentCoversSharing = false` and one with it true, and a contribution item generally: no manifest, no CORS on `info.json` or
   tiles, own-site zoom still works) and on every 404; a `304` of an eligible item carries the header; `X-Robots-Tag: noindex` on
   all; `robots.txt` has `Disallow: /iiif`; there is no `OPTIONS` route.
10. `SecurityHeaderTests` for `/iiif`; `EndpointAccessTests` with the four patterns.
11. Tiling failures (as `PreviewFailureTests`): a source that breaks the decoder counts three attempts and stops; the loop goes on;
    retry resets and records `TilesRetried`; nothing is cut while `IsLowOnSpace` (a fake `IDiskSpace`) or the setting is off; an
    `IOException` pauses cutting and does not count; a success resets the attempts; a failed cut leaves no folder `g + 1`.
12. Switching off deletes the folders and sets `TilesPresent` false (`TileGeneration` stays); on again re-cuts with a higher
    generation; a restore without tiles is found by the sweep. `FileStorageTests`: `DeleteFolder` refuses an empty prefix,
    `tiles/`, `tiles/x/..`, `../originals`, anything not matching the strict pattern, and a symlink out of the root where the
    platform allows one.
13. Export: the field decisions of the `MediaFile` and `ArchiveSettings` rows; an export holds no tile file.
14. `TranslationTests` for the new texts; the manifest's German labels.
15. Browser tests (`tests/Commonage.BrowserTests`): zoom opens, zooms and closes with the keyboard alone, focus returns; no CSP
    violation; no script is loaded before the press; no-JS shows the picture and "Open at full size"; axe on the open dialog; RTL
    and long text; a phone-width run; a `fetch` of the manifest from a second origin succeeds and one for an item that may not
    travel fails.
16. `AccessibilityTests`: the item page with zoom buttons (no new page).
17. `ScaleTests`: time per cut and disk per photo for a 3000 px and a 1600 px source, a manifest for an item with up to **500**
    canvases (not only 200), and time for the start-up sweep over 10,000 tiled photos. There is no rate limit on these GETs, the
    same as `/media`.
18. `scripts/` test: the backup has no `media/tiles/`, and the pre-update size check in `update.sh` leaves tiles out.
19. Which photos are cut: tiles only for photos of published or embargoed items with `MediaLevel.Everything` (contributor items
    included); none for draft, waiting, rejected, withdrawn, `RecordOnly`, or sources of 512 px or less.
20. Purge during a cut leaves no folder (the `DbUpdateException` path and the start-up sweep of orphan `tiles/{guid}/` folders).
21. Generation: off, on, switch `LargePhotos`; the same address never serves two different bodies, the generation never goes
    back, and the ETag changes with source kind and `TileSourceVersion`. An unrelated `DerivativeVersion` bump does not stop
    zoom.
22. Leading zeros: `0` accepted, `00`, `01`, `007` refused; edge-tile rounding matches what OpenSeadragon asks for; the `303`
    `Location` is relative.
23. `Tags` cannot hold person kinds, and only deceased people by name appear in `metadata`.

## Parts

Part 3 comes after M32 parts 1 to 5 ([roadmap.md](roadmap.md)): the viewer's dialog and buttons use the `--ui-*` roles, pass
the styleguide's checklist and work in dark mode.

| Part | Content | Behaviour change |
|---|---|---|
| 1. Tiles | Migration `AddIiifTiles`, `ArchiveSettings.OfferIiif` (hidden on the Settings page until part 3, *or* shown with "has no effect yet"; decided: hidden), `TileLayout`, the cutting step in `MediaProcessor`, `IFileStorage.DeleteFolder`, the purge, the sweep, the System page lines and `TilesRetried`, backup exclusion, export decisions, tests 1, 4, 6 (tiles half), 7 (purge), 11, 12, 13, 17, 18 | None for visitors; nothing is cut while the setting is off |
| 2. Image API and manifests | The image routes in `MediaEndpoints.cs`, `IiifManifest`, CORS, headers, `robots.txt`, `EndpointAccessTests`, tests 2, 3, 5, 6, 7, 8, 9, 10, 14 (manifest), security.md rows | None while off. The `privacy-reviewer` must pass this part before merging |
| 3. Viewer and documents | OpenSeadragon vendored, `zoom.js`, the item page button, link and `<link rel="alternate">`, the setting shown, the handbook in English and German, `docs/operations.md`, roadmap (M31 row and section), CHANGELOG, tests 14, 15, 16, `/walkthrough` | An admin can switch it on; then visitors can zoom and other tools can open manifests |

## Security rows (docs/security.md)

New row **IIIF**: off by default, advised only for archives public on the internet; the same visibility as `/media` checked per request (`VisibleMedia`, Ready, current tiles);
nothing larger than `/media` serves; tiles cut from our own stripped copy, never the original; one 404 for every hidden case;
addresses parsed strictly with ASCII digits; tiles stored under random `StorageId` folders, never named by request input; CORS `*`
only for curator-created items (`Contribution == null`), no credentials, no `OPTIONS` route; no CORS is not access control;
`noindex`; no staff address serves tiles; the viewer vendored, CSP unchanged.
Known limits: copies of a manifest made elsewhere outlive unpublishing; caches up to ten minutes; the media id is public, as in
`/media`; tiles use disk (paused below the warning level); CORS `*` lets websites visited from inside a private network read
published pictures. `docs/operations.md` repeats the last limit and the advice. The "Access", "Browser" and "Beyond the website" rows name `/iiif`.

## Handbook, roadmap and CHANGELOG

- Handbook, English and German (*to verify* the file names): what the setting does, what other people can do with a manifest
  (open it in Mirador, the Universal Viewer, Tropy), what is never in it, the disk it takes, and that photos sent in by visitors
  are not offered to other viewers and stay on the site. Also: switching IIIF on lets other websites copy published photos, and
  taking an item down stops new copies, not old ones (withdraw rather than rely on unpublishing for anything sensitive).
- `docs/development.md`: the media pipeline gains the tiling step and "the only way to a stored file is `Media/MediaEndpoints.cs`"
  mentions `/iiif/3/images`; "Releasing" step 1 names `wwwroot/lib/openseadragon`.
- `docs/roadmap.md`: an M31 row in the milestone table and a section, "Later" item 1 moved there; collections, AV and PDF
  manifests and sizes above 3000 px listed under "Later".
- `CHANGELOG.md` under "Unreleased": "Zoomable photos and IIIF" for admins and visitors; "Under the hood" for parts 1 and 2.

## Later / follow-up

- **Option 2 for contributor items:** a new consent flag `ConsentCoversViewers` with its own wording on the contribution form and
  a migration, so that contributors can agree to other viewers; only then would their items get manifests and CORS. Not in M31.
- A separate small pull request (not M31) changes the `/media` ETag away from `StorageId`.

## Risks

- **Disk on a small machine:** about 20 GB per 10,000 photos. The setting is off by default, the cost is on the Settings page and
  in operations.md, cutting pauses below the warning level, and switching off frees it.
- **A tile served after a photo should be hidden:** the check is per request and in one place; test 2 covers every row; cache is
  ten minutes, as `/media`.
- **The viewer needs a looser CSP:** part 3 stops and comes back to the plan rather than loosening it.
- **A second public file path drifts from `/media`:** the routes are in the same file and share its lookup, and test 5 compares
  sizes.
- **Viewers disagree on the size form (`w,h` versus `w,`) or on fragment ids:** both forms are served; part 2 opens a manifest in
  Mirador and the Universal Viewer by hand from a local run (not in CI) and says what could not be tested.
- **Cutting stops the app:** it runs inside the existing loop with its catch-all; attempts are counted before opening.

## Changes after the privacy review

The `privacy-reviewer` reviewed this plan before part 1; its concerns and the changes that answer them, as in the M29 and M30 plans:

- **C1:** `MayTravel` is only link-preview and feed consent, not consent for other viewers. Manifest, `info.json` and tile CORS
  only for `Contribution == null`; contributor items get own-site zoom only; stated in the rule, the table, the handbook and the
  `OfferIiif` help ("Photos sent in by visitors are not offered to other viewers."; "Switching IIIF on lets other websites copy
  published photos. Taking an item down stops new copies, not old ones."). Option 2 (`ConsentCoversViewers`) under "Later".
- **C2:** eligibility computed in SQL (`f.ArchiveItem.Contribution == null`) or with an explicit `Include`; the trap (`MayTravel`
  on an unloaded `Contribution` is true) is named; test 9 covers a contribution with `ConsentCoversSharing = false` and a
  contribution item generally.
- **C3:** purge race: `DbUpdateException` (concurrency included) caught around the tiler's `SaveChanges` and `DeleteFolder(g + 1)`;
  the sweep also removes `tiles/{guid}/` folders matching no `StorageId`, inside the loop's try/catch; test 20.
- **C4:** tiles only for photos of published or embargoed items with `Everything` (contributor items included, for own-site zoom),
  none for drafts, waiting, rejected, withdrawn; the cut rule and the manifest/CORS rule (`Contribution == null`) are stated apart;
  test 19.
- **C5:** generation is monotonic and never reset; new `TilesPresent` flag; ETag includes source kind and `TileSourceVersion`; test 21.
- **C6:** `rights` only from the item's own `RightsUri`, never `DefaultRightsUri` (added to the never list, test 8); https CC and
  CC0 mapped to the `http://creativecommons.org/...` forms.
- **C7:** `OfferIiif` help, security.md and operations.md say: only for archives public on the internet; known limit "CORS `*` lets
  websites visited from inside a private network read published pictures"; no `OPTIONS` route; "no CORS is not access control".
- **C8:** `DeleteFolder` accepts only `^tiles/[0-9a-f]{32}(/[0-9]+)?/?$` and a strict child of `<root>/tiles` after
  `Path.GetFullPath`; tests for `tiles/`, `tiles/x/..`, `../originals`, a symlink.
- **C9:** half-written folder `g + 1` deleted in the `catch`; IO errors pause cutting and do not count; only Vips and
  `InvalidDataException` count; attempts reset after a success; `LookThroughOlderFilesAgain` when the setting goes off and when
  `LargePhotos` changes; `lastTiled` reset with `lastUpgraded`.
- **C10:** a separate tile-source version, compared only against the version that last changed preview/large, so an unrelated
  `DerivativeVersion` bump does not switch off all zoom.
- **C11:** `Image.NewFromStream` from `IFileStorage.OpenRead` plus `CopyMemory` before the crops, not `NewFromFile`.
- **C12 (part 1 review):** serving only through `VisibleMedia` + `TilesPresent` + freshness, never folder existence or
  `ToHaveTiles`; tiles of items no longer public are never served; `ToHaveTiles` is documented as cutting-only (test: an embargoed
  item is cut but not in `VisibleMedia`).
- **C13 (part 1 review):** after a restore generation numbers can repeat, so `max-age=600`, never `immutable`, and the ETag
  includes `TilesCutAt`.
- **N1:** explicit leading-zero rule (none unless exactly `0`, at most 5 digits); edge-tile rounding tested against OpenSeadragon.
- **N2:** the `303` has a relative `Location`.
- **N3:** sources of 512 px or less get no tiles and no Zoom button.
- **N4:** the dead `ShownTitle` branch is dropped from `label`.
- **N5:** per-language lists from `ArchiveTexts` or one fixed language for `provider.label` and `requiredStatement`; no
  `CurrentUICulture` on a cached address.
- **N6:** `Access-Control-Allow-Origin` set before the entity-tag result so a `304` carries it, only for eligible items.
- **N7:** the `ExportTests` left-out list names only properties; `MaxTileAttempts` and `TileFolder` removed; any computed
  property on `MediaFile` needs an entry.
- **N8:** `StorageBytes` either counts the tiles or skips the `tiles` folder, stated on the System page.
- **N9:** manifest tested with up to 500 canvases; no GET rate limit, the same as `/media`.
- **Answers:** see "Answered" at the end; `scripts/update.sh` and `backup.sh` exclude `media/tiles`; `ArchiveExporter.Version`
  stays 10.

## Decisions (taken 2026-11-28)

Taken by the planner, to whom the maintainer (Seb H.) delegated them; confirmed and changed where noted by the privacy review:

1. **Served:** Image API 3.0 level 0 with static tiles, and one Presentation 3.0 manifest per visible item. No collections, no
   dynamic server, no Search, Auth or Change Discovery API.
2. **Source and size:** tiles are cut from the largest copy visitors already get (`large` or `preview`), never from the original;
   512 px JPEG tiles at quality 85, powers of two.
3. **Current tiles:** source kind, rotation and derivative version are checked on every request; an outdated set is not served
   and its canvas leaves the manifest until it is re-cut.
4. **Visibility:** `VisibleItems` and `VisibleMedia` as for `/media`; a manifest only for `Everything`, `Contribution == null`, at
   least one current photo and the setting on; one identical 404 for everything else.
5. **CORS:** `*` only for curator-created items (`Contribution == null`); none for contributor items (own zoom only) and none on
   404s. `MayTravel` is not consent for other viewers.
6. **Addresses:** `/iiif/3/images/{id}-{gen}/...` in `Media/MediaEndpoints.cs` and `/iiif/3/items/{id}/manifest` beside the JSON;
   ids from the request; fragments for canvases; `noindex` and `Disallow: /iiif`.
7. **Data model:** seven columns on `MediaFile` (`AddIiifTiles`), `ArchiveSettings.OfferIiif` off by default; tiles left out of
   exports and backups and made again.
8. **Pipeline:** a third, lowest-priority step in `MediaProcessor`, one photo at a time, attempts counted first, paused below
   `WarnFreeMegabytes`.
9. **Viewer:** OpenSeadragon vendored, loaded only on "Zoom", in a `<dialog>` with our own buttons, CSP unchanged; no-JS unchanged;
   Mirador and the Universal Viewer decided against.
10. **Manifest content:** only from `PublicItemRecord` and `IiifCanvas`; never the contributor, rights holder, notes, reference
    number, location or people who may be living.
11. **Audit:** the setting through the existing `SettingsChanged`; the tile retry as `TilesRetried`.
12. **Parts:** three, each safe to release because the setting is off; the privacy reviewer must pass part 2.

## Answered (the privacy review's answers to the earlier open questions)

1. Own zoom without CORS for non-eligible (contributor) items is fine, provided no manifest, link or sitemap hint exists for
   them. Resolved: the plan has none.
2. CORS `*` on `full/max` is acceptable for curator-created items only (C1); the private-network limit is documented (C7).
3. The contributor's name stays out of the manifest even with `ShowName`; a name a curator chose goes in `Credit`.
4. Only people who have died, by name, through `VisiblePeople.DeceasedOfItemAsync`, no dates; a test checks that `Tags` cannot hold
   person kinds. Subjects travel as in `/items/{id}.json`.
5. A manifest copied elsewhere after unpublishing is an accepted limit, said in the `OfferIiif` help, the handbook and
   `docs/security.md`.
6. Changing the `/media` ETag away from `StorageId` is a separate small pull request, not M31 (see "Later / follow-up").
7. The five-digit limit and the strict grid are enough; nothing is decoded per request. No GET rate limit, as for `/media` (N9).
8. Resolved *to verify* items: `ArchiveExporter.Version` stays 10 (earlier settings fields were added without a bump; `offerIiif`
   is listed in `docs/operations.md`); the backup excludes `media/tiles` in `scripts/backup.sh` and in the pre-update size check
   of `scripts/update.sh`; a restore leaves no tiles and the sweep re-cuts them.

## Deviations in part 1

- The cutting loop looks again every ten minutes when idle, because publishing an item does not wake it. A pause (low disk, disk error) is one minute.
- A real disk fault (disk full, `UnauthorizedAccessException`, any other `IOException`) pauses cutting and gives the attempt back. A missing source file (`FileNotFoundException`, `DirectoryNotFoundException`), `InvalidDataException` and the image library's errors count against the photo, with no pause and no 'disk refused' state.
- The old generation's folder is removed after the new one is saved; if that removal fails it is only logged, and a purge or switching off removes the whole `tiles/{id}/`.
- `test-update.sh` is not changed; the `update.sh` exclusion is only a size estimate. `test-backup-restore.sh` pins the backup exclusion.
- Not covered by tests: a `DerivativeVersion` bump leaving tiles alone, and the symlink refusal on machines that cannot make links (the test returns early there).

## Deviations in part 2

- The rule is a query, `IiifTiles.Served(db, identity)`, not `IiifTiles.IsCurrent(file, identity)`: it is `VisibleMedia` plus `TileQueries.HaveCurrentTiles`, so the freshness rule stays written once and the routes cannot use it without the visibility check. Part 3 uses the same query for the item page.
- The `303` of the bare service has the path `/iiif/3/images/{id}-{gen}/info.json` (with the path base), not the relative `info.json`: resolved against `.../{id}-{gen}` that would lose the last segment. It carries the CORS header of an eligible item, or a viewer elsewhere could not follow it.
- The column is `TilesStamp` (a random Guid, new with every cut; migration `AddTilesStamp`), not `TilesCutAt`: a time in the entity tag, even hashed, could be found again and would date an item approved during an embargo. Read `TilesStamp` where this plan says `TilesCutAt`. The ETag is `"t{id}-{gen}-{source}-{tileSourceVersion}-{stamp}-{part}"`.
- `IiifManifest.From` also takes the item's own `RightsUri` (the record's may be the archive's default), and the interface languages with one localizer whose culture is set per language.
- There is no "untitled" label: a published item always has a title (N4).
- An `OPTIONS` request is answered by the app's error page (status 200, as for every address that only takes `GET`); it carries no `Access-Control-*` header, so a preflight still fails.
- Not done: opening a manifest in Mirador and the Universal Viewer by hand.
- Not in the plan: reading an export now gives a contributor's item a contribution without personal details, so that it is not offered as the curators' own. The manifest's label for the archive's name without a credit is "Source", not "From".
