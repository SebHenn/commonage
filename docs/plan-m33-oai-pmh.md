# Plan for M33: OAI-PMH

Status: **planned on 2026-12-22; both parts built (0.10.0).** Two parts, each its own pull request, behind a setting that is **off by default**,
so a release between the parts changes nothing for visitors. The `privacy-reviewer` agent reviews this plan and runs again after
each part. Claims not checked in the code are marked *to verify*. Roadmap "Later", item 2: "OAI-PMH, off by default, limited by
consent and rights".

## What is wanted

Libraries, aggregators and research portals harvest Dublin Core records from a small repository by asking `/oai` for the
records changed since a date. Commonage already writes the Dublin Core of an item (`PublicItemRecord`, an allow-list, used by
the item page and `/items/{id}.json`). OAI-PMH is a second door onto the same records, nothing more.

Kept out on purpose: any metadata format other than `oai_dc`, sets other than collections, harvesting *from* others, push
notification, OAI-ORE, and deleted-record tombstones in the first version (see "Decisions").

## The rule, stated once

**OAI-PMH shows what the feed and `/items/{id}.json` already show, to the same readers, and nothing else.** A record exists only for
an item in `db.VisibleItems` that is either a curator's own item or a contribution whose contributor agreed to sharing beyond the
website (`Contribution == null || Contribution.ConsentCoversSharing`, the rule `PublicFeeds` uses), while the archive allows
search engines and an admin has switched `OfferOai` on. Its fields come from `PublicItemRecord.From`, never from an entity, so
a new field stays private until someone adds it there. Every other case (unknown id, unpublished, embargoed, in the bin,
contributor without that consent) answers the same `idDoesNotExist` or empty list as an item that never existed.

## Decisions

Changed after the privacy review (see "Changes after the review" at the end).

- **Setting `OfferOai`** (admin only, off at first) with a required **`OaiContactAddress`**. The protocol makes `Identify` carry an
  `adminEmail` that anyone can read and aggregators keep for good, so: a warning at the field that it is published, a syntax
  check, XML escaping, the audit entry says "changed" without the value, it is never shown on a regular page and is read only by `/oai`
  (it sits on `ArchiveIdentity`, which every view can reach, so a template must never print it), and the export decision is stated (left out: it is a publishing choice of this installation).
- **One address, `/oai`**, GET only (POST answers 405). Unknown, repeated or missing arguments answer `badArgument`. Verbs
  `Identify`, `ListMetadataFormats`, `ListSets`, `ListIdentifiers`, `ListRecords`, `GetRecord`; format `oai_dc` only. With the
  setting off the address answers the same 404 as an unknown address (not protocol XML).
- **Identifiers use a new public address.** Nothing in the code is one (`BaseAddress()` is the request's scheme and host and
  `AllowedHosts` is `*`), and a forged Host header would otherwise put a foreign host into cached identifiers. Part 1 adds an
  admin setting **`PublicAddress`** (HTTPS address of the archive, required to switch `OfferOai` on); identifiers are
  `oai:<its host>:<item id>` and `dc:identifier` is built from it. If an admin changes it, the notice says harvesters' stored
  identifiers change with it.
- **Eligible items** are exactly the feed's: `VisibleItems` and (`Contribution == null` or `ConsentCoversSharing`) and
  `AllowSearchEngines`. An item that is not `MediaLevel.Everything` stays listed, without files, like in the feed. Every filter is
  applied on every page, never taken from a token.
- **Datestamps** are UTC days: the later of `UpdatedAt` and the day the item became visible (`PublicFrom ?? PublishedAt`, the
  rule `Visibility` uses, republishing counts as becoming visible again). Edits made before that day are hidden. An edit that
  does not touch `ArchiveItem.UpdatedAt` (consent turning on, a tag or collection renamed, a person becoming deceased, a file
  becoming Ready, a media level change, `OfferOai` switched on) is not seen by incremental harvests; the docs say a harvester
  re-harvests in full after such changes. `earliestDatestamp` is computed over eligible items only, and is today if there are none (a day that moves).
- **Deleted records: `deletedRecord` is `no`.** A binned, unpublished or consent-withdrawn item disappears from the lists. Anything
  already harvested stays with the harvester: this is a limit, written in `docs/security.md` and in the curator text ("what a
  harvester has taken cannot be called back"). A content-free tombstone (id and date only) is a decision for a later part,
  because it would tell later harvesters that something once existed.
- **Resumption tokens** are signed with the data protection API, bound to the verb and arguments, and carry only the cursor
  (datestamp, id). Stated limit: an item that changes between two pages can be skipped or repeated. No `completeListSize` and no
  `expirationDate`. A bad token answers `badResumptionToken`. 100 records a page.
- **Sets** are collections that hold at least one eligible item. An unknown set and a collection with only ineligible items answer
  the same error; `noRecordsMatch` and `badArgument` are not used to tell them apart.
- **Text** inside records is in the material's language (`xml:lang`); protocol messages are English.
- **Load.** `AddRateLimits` has no limiter for GET, so part 1 adds a per-IP partition for `/oai`. `Cache-Control: public,
  max-age=600` is only a header and any varied query bypasses it, so queries read only the allow-listed columns, the
  datestamp ordering is an indexed column (a stored "visible since" day is kept for it if a plain ordering cannot be indexed;
  *to verify*), and the number of arguments and their length are capped.

## Parts

1. `OfferOai` and the contact address in Settings (German text, audit, export decision, migration, `docs/operations.md`);
   `PublicAddress`; `/oai` with `Identify`, `ListMetadataFormats`, `ListSets`, `GetRecord`; `PublicItemRecord` to `oai_dc` XML. Nothing on the
   public pages changes.
2. `ListIdentifiers` and `ListRecords` with `from`, `until`, `set`, resumption tokens; docs for curators ("Offering the archive
   to harvesters", English and German), `docs/security.md` row, CHANGELOG.

## Tests (few, each pinning behaviour)

- A matrix over item states (published, unpublished, embargoed, binned, contributor with and without sharing consent,
  `MediaLevel` not Everything) that must give the same answer through `GetRecord`, the lists and the sets as through the feed.
- A walk through `ListRecords` pages with a resumption token that returns every record once, and rejects a changed token.
- With the setting off, or without a contact address, `/oai` answers the same 404 as an unknown address; `EndpointAccessTests`
  lists `/oai` as public on purpose (*to verify how that test models a setting*).
- Output is valid against the OAI-PMH XML schema for `Identify` and `oai_dc` records (schema kept in the tests, not fetched).

- Also: `earliestDatestamp` with only unpublished items present; the Host header cannot change identifiers; the GET rate limit
  answers 429 past the cap; a consent change after a harvest drops the item from the next full harvest; an unknown set and a set
  of only ineligible items answer alike; the setting switched off again stops answering despite the cache header.

## Risks and open questions

- Whether a day-granularity datestamp from `UpdatedAt` reveals anything the page does not (the privacy review decides).
- Whether harvesters expect `deletedRecord` of `transient` before they register a repository; if so, tombstones become part 3.
- No real harvester was tried: validating with the OAI-PMH validator or a harvester is a manual step to report.

## Changes after the review

The privacy review found no flaw in the core rule (it is the feed's query, which is stricter than `/items/{id}.json`). It asked for:
a real public address (there was none), a rate limit (GET had none), a precise datestamp rule and a list of changes that do not
move it, `earliestDatestamp` over eligible items, the withdrawal limit stated for `deletedRecord=no`, the contact address treated as
published personal data, signed tokens with filters re-applied each page, one error for unknown and ineligible sets, and the
extra tests above. All are in "Decisions".
