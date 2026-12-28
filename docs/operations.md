# Running an archive

This guide is for the people who run a Commonage archive with Docker Compose. The full deployment guide
(HTTPS, a server on the internet) follows with v0.1.

## Accounts

Admins manage accounts under "Manage archive" → "Accounts".

- **Curators** review contributions, describe, publish and delete items, empty the bin, and manage collections and
  contribution links.
- **Admins** can also manage accounts, export the archive, read the activity log and open the System page.

Commonage sends no emails. A new account gets a **setup link** instead of a password; the admin passes it on (by
their own email, a message, or in person), and the person chooses their own password with it. A link works once
and for seven days. If someone forgets their password, an admin creates a new setup link; earlier links stop
working then.

Earlier texts of items (table `ItemRevisions`) are kept as long as the item is, and go when it is deleted for good. They are not
part of the export, which holds what is true now; a restore from a backup brings them back with the rest of the database.

An account can have a display name, and Commonage remembers when it last logged in (table `StaffProfiles`). Both are shown to
admins on the Accounts pages only, and are not part of the export, which holds no accounts. The activity log names the account
by the email address it had when something was done, so it stays true after a rename or a deleted account.

Disabling an account ends its logins within a minute. Admins cannot change, disable or delete their own account, so
there is always at least one admin left. Everyone changes their own password under "Change password".

The first admin comes from `COMMONAGE_ADMIN_EMAIL` and `COMMONAGE_ADMIN_PASSWORD` in `.env`, only while the archive
has no accounts yet.

### Authenticator apps

Under "Change password" → "Log in with an authenticator app", each person can add a code from an app on their phone to
their login, such as Aegis, 2FAS, Google Authenticator or Microsoft Authenticator. They scan a QR code, type one code to show it
works, and get ten recovery codes, each of which logs them in once without the phone. With the app, a password alone is no
longer enough to log in. "Settings" → "Logging in" can require it of everyone who manages the archive; each of them then sets
it up the next time they open those pages, and nothing else opens for them until they have, original files included.
"Accounts" shows who uses one.

Someone who loses their phone and their recovery codes asks an admin, who opens their account and chooses "Turn off the
authenticator app". Commonage sends no emails, so this is the way back in: make sure it is really them asking. They then log
in with their password and set up the app again. An admin cannot do this for their own account, so for the only admin, or for
everyone after the login key was lost, it is done on the server:

```sh
docker compose run --rm web reset-two-factor admin@example.org
```

Every change to an authenticator app, and every login with a recovery code, is in the activity log.

### Login keys

Logins, setup links and form tokens are signed with keys that are kept in the database, so that they survive a new container
and a restore. The authenticator apps' secrets and the recovery codes are encrypted with them too. These keys are encrypted
with `COMMONAGE_LOGIN_KEY` from `.env`, which is not in the database or in the backups, so a stolen backup alone cannot be used
to log in. Without that setting, admins see a notice. `scripts/update.sh` adds one to `.env` when it updates an archive that
has none.

The first start with a key removes the keys that were stored without one. **Everyone logs in again once**, and setup links
created before stop working.

**Keep a copy of `.env` apart from the backups**, for example in a password manager. If the key is lost, or a restore runs
with another one, nothing in the archive is lost, but everyone is logged out, setup links stop working, and nobody who uses an
authenticator app can log in until their app is turned off: by an admin who does not use one, or with `reset-two-factor` on
the server for each of them. Then they set it up again.

## Activity log

"Manage archive" → "Activity log" (admins) lists who did what and when: items created, changed, published,
unpublished, moved to the bin, restored and deleted, photos added and deleted, contributions received, accepted, rejected and withdrawn,
contributor details removed, collections and links changed, accounts managed, exports. Each item's edit page shows
its own history to all curators. It can be narrowed down by who did something (an account, a contributor, or "Automatic"),
by what it was about (items, photos, contributions and links, collections, accounts and logins, or export and settings),
and by a title or name.

The log keeps the title of an item even after the item is deleted, and the account name even after the account is
deleted. It holds no contributor names or email addresses. The app never changes entries, and only deletes them once they
are older than the archive keeps them.

## How long records are kept

"Settings" → "How long records are kept" (admins). Both start as "Always", so an update deletes nothing.

- **The activity log**: always, or for 1, 2, 5 or 10 years. It names the accounts that changed something, which is personal
  data too. Older entries are deleted a few times a day, and the log notes each time with an "Automatic" entry, which is
  then the newest one. The shortest time is a year, so changing the setting cannot hide what happened recently.
- **Rejected and withdrawn contributions**: until a curator deletes them, or for 3, 6, 12 or 24 months after the
  decision. They hold the contributor's name and email address, and material that will not be published. When their time
  is up, they go to the bin, where they can still be restored for 30 days, and the log records it as "Automatic". One that
  is restored, or rejected again, starts its time anew. For contributions rejected or withdrawn before this setting
  existed, the time starts with the update that added it, because when they were rejected is not recorded reliably.

Backups keep older copies until they are replaced, and the privacy text says so.

## Settings

"Manage archive" → "Settings" (admins) makes the archive your group's own, without touching any files on the server: its
name, logo and colour, the language it falls back to, the time zone for curators' pages, and whether search engines may
list it. A colour too light for white text is refused, with a similar one that works.

The pages About, Contact, Privacy and Imprint are written there too, as plain text. An empty page is not shown, except
Privacy, which comes with a description of what Commonage stores. **That text is a template and not legal advice.** Adapt it
to what your group does, and find out whether your country requires an imprint.

The list on "Manage archive" shows what is left to set up, and stays until everything is done.

**Language of the material** is the language most items are described in, which can be any language, not only one of the
interface. Item pages, lists and the feed mark what curators and contributors wrote with it, so that screen readers read it aloud
in the right language, also to a visitor who reads the interface in another one. "Several languages, none of them most" marks
nothing, because a wrong language is worse than none.

Dates typed into a form are read in that language, in those ticked under "Dates can also be written in", and in the language of
whoever types them. Month names work in any language that writes them as words, also without accents, such as "Marz 1953" or "12 pazdziernika 1953".
Words such as "circa" or "before" are known in English and German so far. Until an admin saves this, dates are read in English
and German, as before, and saving the settings without a change keeps that. A stored date is only the days it stands for, so
changing the languages never changes an item.

Curators have their own guide: [curator-handbook.md](curator-handbook.md) ([deutsch](handbuch-kuratoren.md)).

## Rights and catalogue details

On each item, curators can say what others may do with it, as a standard statement with a plain label. "Settings" has a
default for items without one of their own. Each item page tells visitors what applies, with the credit if there is one. Without a
statement or a default, it tells them to ask. "Who holds the rights?" stays with curators.

A contributor's answer only suggests a statement: a free licence only if they offered one themselves, and never if they do not know
who made it. Their offer is stored in the words they saw, as part of the consent. A curator decides, because a free licence cannot be
taken back from those who have already reused something.

## Beyond this website

If search engines may list the archive, it also has a feed of the latest 30 items at `/feed.xml`, a list of its public pages at
`/sitemap.xml`, named in `robots.txt`, and what a link shows when it is pasted into a messenger. Switching that setting off ends all
of them at once, though what was already copied elsewhere stays there.

Contributions sent in before this was added agreed to "this website" only, and stay under that: `consentCoversSharing` is false, so their
picture and text stay out of previews, and the whole item stays out of the feed. A link to one still shows its title. There is no
button to change this, because it would take the contributor's agreement, which the archive has no record of.

"Catalogue details" (reference number, where the original is kept, received from and when, notes) are for curators only and
stay out of public pages and public search. A reference number typed into the search on "Manage archive" finds its item.

## Picture sizes

Each photo has a preview and smaller sizes for lists, made when it is uploaded. When a new version of Commonage adds a size,
the archive makes it for older photos in the background, whenever no new upload is waiting. Nothing goes offline meanwhile,
and it continues after a restart. On a small server with many photos this can take hours, and the larger size adds about
0.1 to 0.3 MB per photo to the disk.

### Records for harvesters (OAI-PMH)

Three settings (`OfferOai`, `PublicAddress`, `OaiContactAddress`, all on the Settings page) switch on `/oai`, where libraries and
research portals collect the Dublin Core records of published items. It is off by default; while it is off, or without both
addresses, or while "Let search engines list this archive" is off, `/oai` answers the same empty "not found" as any unknown
address. `PublicAddress` is the https address the archive has on the internet and names the items (`oai:<host>:<id>`); it is
typed by an admin and never read from a request. `OaiContactAddress` is published to anyone who asks and kept by portals, so it
should be the group's own mailbox. The three settings are left out of the archive export on purpose, so a copy of an archive
starts with the records off. The verbs are `Identify`, `ListMetadataFormats`, `ListSets`, `GetRecord`, `ListIdentifiers` and `ListRecords`, with 100 records a
page and resumption tokens that the archive signs (a restart of the archive with a new key ring makes older tokens invalid, which a
harvester answers by starting again). Each address has 1200 requests an hour.

A record's date is the day of the item's last edit, or the day it became public. Some changes do not move it, so a harvester that
only asks for what changed since its last visit does not see them: a renamed or merged tag or collection, a photo added or
removed or becoming ready, a changed media level, a contributor allowing sharing, a person becoming deceased, and switching the
setting on. A harvester should fetch everything again now and then (the full list without a "from" date); the curator handbook says
so too.

### Zoom pictures

For viewers that zoom into a photo, the archive can cut each photo into small square tiles of 512 pixels at several
magnifications (static IIIF tiles). The setting "Offer zoom, and photos for other viewers (IIIF)" (`OfferIiif`, admins only, on the Settings page) is off by default; while it is off, nothing is cut, the `/iiif` addresses answer "not found", and tiles that exist are removed in the background. While it is on,
the archive cuts them last of all, one photo at a time, only for photos of published items that show their media and
only when the picture is bigger than one tile. A tile is made from the preview, or from the large copy when "large photos"
is on, never from the original, so it carries no camera or location data.

- **Cost:** a photo of 3000 x 2250 pixels becomes 44 tiles and takes roughly as much disk as its large copy again; one of 1600 x 1200 becomes 17 tiles. The System page shows what all zoom pictures take.
- **Not in backups:** `backup.sh` leaves `media/tiles` out, and `update.sh` leaves it out when it checks that a backup fits. After a restore the archive notices at start that tiles are missing and cuts them again.
- **Failures:** a photo whose picture breaks the image library is tried three times and then left alone; "Try the failed ones again" on the System page starts it over and is recorded in the activity log. A disk error does not count against a photo: cutting waits a minute and tries again. Below the free-space warning (`Uploads:WarnFreeMegabytes`) cutting waits.
- **Other viewers:** while it is on, an item curators made has a manifest at `/iiif/3/items/{id}/manifest` that viewers such as Mirador can open; photos sent in by visitors are not offered to them. Switch it on only for an archive that is public on the internet: any website a visitor opens can read the published pictures, also from inside a private network. Behind a proxy, the addresses in the answers come from the forwarded headers, as for the sitemap.
- **Export:** the export has `offerIiif` in its `settings`. Tiles and the columns that track them are left out of the export; they are made anew from the previews.

## The bin

Deleting an item or a photo moves it to the bin ("Manage archive" → "Bin"), so a mistake can be undone. It disappears
from the archive at once, public pages and exports included, but curators can restore it for 30 days. After that the
archive deletes it for good, with its original files; the activity log records this as "Automatic". An item comes
back as it was, so a published item is public again. People and stories go to the bin the same way: a person in the bin is gone
from the pages, the search and exports at once, and is restored with their names and links. The log records the automatic deletion
of a person as "Automatic", without a name.

"Delete for good" in the bin does not wait for the 30 days. Use it for spam that takes up space, and when someone asks
for their material to be removed.

## The System page

"Manage archive" → "System" (admins) shows in one place what whoever runs the server should keep an eye on:

- **The checks behind `/health`**: the database, the media folder, free disk space, the last backup and the clean-up (the times records are kept, and emptying the bin: it shows when the last round failed, until one works), each "All right",
  "Needs attention" or "Not working".
- **Disk**: free space, how much the media folder and the database take up, what was added in the last 30 days, and how
  long the free space lasts at the pace of the last 90 days. The media folder is measured at most every 15 minutes, because
  reading every file of a large archive takes a moment.
- **Backups and keys**: the last backup, the last restore test, and whether the login keys are encrypted.
- **Previews**: how many photos wait for their previews, and those for which none could be made, with "Try again" for one or
  all of them. A file the archive cannot read will fail again; its original stays safe and curators can download it from the item.
- **Zoom pictures** (only while they are switched on or some exist): how many photos have theirs, how many wait, how much disk they take, those that could not be made with "Try the failed ones again", and whether cutting waits for disk space or a disk that works.
- **Dates to look at** (only when there are some): items whose stored days differ from what the date text means with the current reading rules, the stored and the new days side by side, each linking to its form. Saving an item reads its text again, so that is the fix; nothing changes on its own. Dates taken over from an export can differ on purpose. The first 100 are shown. An item whose text cannot be read at all is not listed, because saving it would not change its days.
- **Original files**: how many originals were read and compared with their checksum in the last 30 days, and those found missing, unreadable or different, each linking to its item (or to the bin). A little is read every quarter of an hour (about 1 GB), the longest-unchecked first, bin included; a good file is looked at again after 30 days, a damaged one after a day, so a restored file is cleared soon. A damaged original makes `/health` answer "Degraded" (the "originals" check). The archive only reports: restore the file from a backup made before it was damaged, and never move files in by hand while the app writes. The check is not exported; a restore starts it afresh.
- **Files no photo owns** (only when there are some): stored files, older than a week, that belong to no photo, bin included. A crash or a failed deletion after "Delete for good" can leave one, and it stays in every backup. The page counts them with their size and how many are originals, and "Delete these files" removes them after a confirmation. The archive never does it on its own: after a restore from an older backup than the files, good originals look the same. The list is looked up again when you confirm. The deletion is in the activity log, without file names.
- **Software**: the version, PostgreSQL's version, the last change to the database, and whether search ignores accents with
  the PostgreSQL extension `unaccent` or with the built-in folding.

## Health check for uptime monitors

`/health` answers with one word, and nothing else, so visitors learn no details:

| Answer | HTTP status | When |
|---|---|---|
| `Healthy` | 200 | Everything is all right. |
| `Degraded` | 200 | The disk is filling up or uploads have stopped, or the last backup is older than `Backups__WarnAfterDays` (3 days), or there has been none, or the last round of the clean-up failed (the log says why; it tries again every six hours and is checked afresh after a restart). The archive itself still works. |
| `Unhealthy` | 503 | The database cannot be reached, the media folder cannot be written to, or the newest original is missing from it. |

**`Degraded` still answers with 200**, so `scripts/update.sh` does not roll back an update because of an old backup, and an
uptime monitor that only looks at the status code does not notice it. To be told about it too, set the monitor to look for the
keyword `Healthy` in the answer (most monitors, such as Uptime Kuma, call this a keyword or content check).

"The newest original is missing" usually means that the media volume is not mounted, so the app writes into an empty folder
in the container, or that a database was restored without its files. Check `docker compose config` and the restore. If only
that one file is lost, its item shows it; delete the photo there, or upload it again, and the check looks at the next one.

## Importing from a spreadsheet

Curators can import a CSV and a ZIP file on the page **Import a spreadsheet**. For more scans than a web page can send (a ZIP is
accepted up to 4 GB), put a folder into the `import` folder of the media volume, for example `import/shoebox-1/`; it then shows in
a list on that page. Remove it afterwards: the app never deletes it.

What curators send waits in `import-staging` on the media volume until the import is done, or a day, and then it is removed. An
import of thousands of rows takes minutes and runs inside one web request, so a reverse proxy in front needs a long timeout (an
hour is plenty), and the page must stay open. If it breaks off, running it again leaves out what is already there. Importing is
refused while the disk is nearly full, like any upload. Imported items are always drafts and are recorded in the activity log.

## Disk space and limits

A full disk also stops the database, so the archive stops taking in files before that happens:

- Below 1 GB free (`Uploads__MinimumFreeMegabytes`), uploads and contributions are refused with a friendly message.
  Curators can still edit text.
- Below 5 GB free (`Uploads__WarnFreeMegabytes`), admins see a notice on "Manage archive".
- One contribution link takes in at most 5 GB of files a day (`Contributions__MaxUploadMegabytesPerLinkPerDay`). After
  that, people can still send text. Raise it for a big event.
- One address can try to log in 100 times an hour (`Login__MaxAttemptsPerHour`), on top of the lockout of a single
  account.

These go in the `environment` of the `web` service if you need other values. What is in the bin counts towards the disk
until it is deleted.

## Person tags become people (version after 0.7)

The update that adds people converts every tag of the kind Person into a person in its migration (`PersonTagsToPeople`), once. It cannot be undone by going back one migration: restore the backup that `update.sh` made. A tag with at least one item that visitors can see (published, not in the bin, an embargo that has ended before today, if there was one) becomes a person who may be living; every other tag becomes a person only curators see. Items keep their links, bin included, and lose the tag; the search words of those items are rebuilt. Afterwards the dashboard card "People from former tags" and `/Admin/People?review=1` list the people nobody has chosen for yet. The number of converted people is not logged; the activity log has one line "tags converted".

## Personal data

Contributors may ask what the archive holds about them, or ask for it to be changed or removed. "Manage archive" →
"Contributors" finds everything a person sent in or is named as the photographer or author of, by part of their name
or email address, including items in the bin. On each item, curators can:

- **Remove name and email address.** The material stays, with its rights statement, photographer or author and
  consent text; the contributor is no longer credited.
- **Mark as withdrawn.** For a contributor who takes back their consent. The item is hidden at once and can never
  be published again; it would have to be sent in anew.
- **Move the item to the bin, then "Delete for good"** there, with all its photos and original files. Until that second
  step, the data is still in the archive.

Backups still contain removed data until they are replaced. Delete backups you no longer need.

**Restoring an older backup does not bring removals back.** The archive keeps a list of what has been removed since it was
started: items, photos, stories and people deleted for good or moved to the bin, and contributions withdrawn. The list holds
no names or titles, only a hash of each item's number and creation time (or the random name of a photo) and the day, in
`App_Data/ledger/erasures.jsonl` in the files volume, beside the folder of uploaded files, so that a restore (which replaces the
database and that folder) leaves it alone. When the app starts it compares the list with the database and deletes again what
was deleted for good, bins again what was binned and withdraws again what was withdrawn; the activity log says "Removed again what
had been removed before the archive was restored from a backup" once, and the app's log says how many. Each backup carries a copy
(`erasures.jsonl`), and a restore adds its lines to the list already on the server, so a new server that restores the backup also
starts with it. What the list cannot do: it does not know about removals that were never written to it (before this version, or
when the file could not be written, which the log reports). The files that an old backup brings back with its uploads are deleted
together with the item or photo the replay deletes.

## Reading an export

Admins can read the ZIP file of a Commonage export on the page **Read an export into this archive** (linked from Export). The
file is kept in `import-staging` on the media volume until the import is done, or a day. It shares the one-at-a-time lock with
the spreadsheet import and runs inside one web request, so the reverse proxy needs the same long timeout. A ZIP file of more than 4 GB
cannot be sent through a web page: put it into the `import` folder of the media volume (directly in it, not in a subfolder), and the
page lists it under "Or a ZIP file on the server". It is read where it lies and the archive never deletes it. The Export page says
beforehand when the archive is too large for an import to read back (more than 20,000 items, 100,000 files or 8 GB of originals) or too
large to send; backup and restore have no such limit and are how to move a large archive to another server. Limits: a ZIP of at most
4 GB sent over the web; `archive.json` at most 256 MB when unpacked, counted as it is read; at most 20,000 items, 5,000 collections, 50,000 tags and
500 files per item and 100,000 files in all; at most 8 GB of files in all; at most 50 new collections per run; the dry run keeps
at most 10,000 lines and counts the rest. The format versions 4 to 10 are read. Stories in an export are counted in the dry run and not imported. People arrive with the items that name them (an older export's tags of the kind Person arrive as people too), each as a new person that only curators see (at most 50,000 people, 20 other names per person and 200 people per item are read); the dry run counts them, and nothing is matched with a person that is here. Every
item is a draft, and the activity log records the run ("Imported items from a Commonage export", with counts only) and each
new collection, never a title of the other archive's contributors or their details. The database is only added to: nothing is
changed or removed, so a run that breaks off can be run again. A file that cannot be stored (a full disk, a broken ZIP entry) is
counted and shown, never explained with the system's own error text; its item stays a draft with the photos that did arrive and the
activity log has the line for those. The import never adds to an item that is already there, so such an item is not completed by
running again: add the photos by hand, or put the draft in the bin and run the import again. Items from the export carry the
credit and rights holder a curator typed in. An item a contributor sent to the other archive stays a contributor's item: it keeps what was agreed to (rights statement, named photographer or author, reuse offer, consent text, date), without the contributor's name, email address or reference code. The run does not stop when the browser tab is closed. The ZIP file waits in a folder
only the account running the app can read (on Linux and macOS).

How a run fails: only a failed file or save (`IOException`, the ZIP reader's errors, `DbUpdateException`, `NpgsqlException`) is
counted and survived; the warning in the application log names only the exception type and the item's number in the export, never a
file name or message. After 5 failures in a row (a full disk or a lost database) the run stops and creates no further items; it
also stops between items when the app is shutting down. The page then says how many items were not tried, and the same file can be
chosen again for the rest. Any other exception ends the run, but the lock is released, the staged copy removed and the run's line in
the activity log ("items / photos") and the "Added photos" lines are written first. A photo whose save fails has its stored original
removed again. Each draft that lacks photos has a line "Could not add every photo of this item while importing" in the activity
log. A very large import can outlast the browser's or the reverse proxy's wait, so the page may time out while the import goes on;
the result is the line in the activity log.

## Export

"Manage archive" → "Export" (admins) downloads the whole archive as one ZIP file. It needs no Commonage to read, so
the material can always move to another system, or be handed to a public archive:

| Path | Contents |
|---|---|
| `archive.json` | All collections and items, complete: titles, descriptions, dates as written and as a range, tags, status, contribution details, and for each file its original name, type, size and SHA-256 checksum. Times are UTC. |
| `items.csv` | The items as a table for spreadsheet programs (UTF-8). Text that starts with `=`, `+`, `-` or `@` gets a leading apostrophe, so a spreadsheet never runs it as a formula. |
| `files/<item id>/<file id>-<name>` | The original files, exactly as uploaded. |
| `README.txt` | A short description of the above, in the language of the admin who exported. |
| `README.en.txt` | The same in English, if the other one is not. |

An item's title can be empty in a full export: a draft from "Add many photos" that nobody has named yet. Each file says its
`position` among the item's photos and its `rotation`, how far curators turned it in degrees clockwise. The file itself is the
original, which is never turned, so whoever uses the export has to apply that. Files are listed in order. `needsTranscription` is
in a full export only. A contribution says what the contributor offered (`reuse`) and whether they agreed to more than this website
(`consentCoversSharing`). `settings` has `contentLanguage`, the language of the material as a code such as `de` (`mul` for several,
none of them most, and null if never chosen), and `otherContentLanguages`, separated by commas. `activityLogKeptYears` and
`rejectedKeptMonths` are how long records are kept (null for always), and each item's `rejectedOrWithdrawnAt` is when that time
started for it.

`archive.json` has `"format": "commonage-export"` and `"version": 10`. Version 10 added `people`, after `stories`: each person has `id`, `publicId`, `name`, `sortName`, `disclosure` (`Hidden`, `MayBeShown` or `Deceased`), `born` and `died` (as the dates of an item: `text`, `from`, `to`), `biography`, `curatorNote`, `createdAt` and `names` (each other name with `name`, `kind`, `language` and `shownToVisitors`), and each item lists the `id`s of its people under `people` (the spreadsheet `items.csv` has a `people` column with their names). A copy of everything with personal data holds all people who are not in the bin. Without personal data it leaves out people only curators see, every `curatorNote`, other names that are not marked for visitors and the dates of anyone who may be living. A copy of what is public holds only the people visitors may see, with `publicId`, `sortName`, `disclosure` and `curatorNote` left empty. Version 9 added `stories`, after `items`: each story has its `title`, `summary`, `status`, `createdAt`, `publishedAt`, `position` and its `blocks` in order, and a block is a `Text` (with `text`) or an `Item` (with the `itemId` of an item under `items`, and a `caption`). An export of published items has only published stories, and in them only the blocks of items that are in that export. A copy of everything leaves out stories in the bin and the blocks of items in the bin. Version 8 added `publicFrom` to each item (the day an embargo ends, or empty); an export of published items has no item that is still embargoed. Version 7 added `mediaLevel` to each item (`Everything` or `RecordOnly`). In an export of published items, the files of a record-only item are left out, because visitors never get them. Version 6 added `pageCount` to each file (for a PDF, how many pages have a preview; the page pictures and the text read from a PDF for search are left out, because they can be made again from the file). Version 5 added `helpWanted` to each item, also in an export of published items, because the page "Can you help?" shows it. Version 4 added `tags`, each with its `name` and `kind`
(`Topic`, `Place` or `Person`); items still list their tags by name. Each collection also has its `position` among the others,
the `sort` of its items (`RecentlyAdded`, `OldestFirst` or `NewestFirst`) and `coverFileId`, the `id` of the file chosen as its
cover, or null when none is chosen or that file is not in the export. Items also have `notes`, the messages visitors sent through
"Do you know more about this?" (kind, message, when received and dealt with); they are null in an export of published items, and
a note's `message`, `name` and `email` are only there with personal data. `settings` has `acceptVisitorNotes` and `offerIiif`. Version 3 added each item's rights, credit and catalogue
details and each photo's description; in `items.csv`, `rights` and `rights_holder` are now the item's own, and the contributor's
answers moved to `contributor_rights` and `contributor_rights_holder`. Contribution links, with their settings such as inviting visitors from a collection, are not exported; a contribution only
names the title of its link. An export of published items leaves out what only
curators see. Without personal data, it also leaves out rights holders, credits, "received from" and internal notes. Version 2 added `settings` with the archive's name, pages and colours, and the logo under `branding/`. While exporting, every file is checked against
its checksum. A file entry with `"problem": "missing"` was not found in storage, `"checksumMismatch"` means it has
changed since the upload; both need looking into.

Contributors' names and email addresses are only included when asked for (`"includesPersonalData": true`). Such a
file needs the same care as the archive itself. Every export is recorded in the activity log.

Items and photos in the bin are not part of an export.

## Backup and restore

A backup is the database (everything except the files) plus the uploaded files. Run from the folder with
`compose.yaml`, on Linux, macOS or Windows (Git Bash):

```sh
scripts/backup.sh                    # writes backups/commonage-<date>-<time>/
scripts/backup.sh /mnt/usb-disk      # or into another folder
```

Each backup folder holds `database.dump` (`pg_dump`), `erasures.jsonl` (the list of removals, see [Removing something for good](#personal-data)), `media.tar` (all originals and previews, but not the zoom pictures, which are made again, nor the staging folder of imports) and `SHA256SUMS`.
A backup is written to a hidden `.partial-commonage-...` folder and renamed only after the dump and the archive have been read back, so a failed
backup leaves no `commonage-*` folder that could take the place of a good one. The app can keep running during a backup; files that
change while it is read (an upload arriving) are not an error. The database is saved first, so a photo uploaded meanwhile may be in
`media.tar` without being in the database, which does no harm.

**Keep backups somewhere else.** A backup on the same disk is lost with the disk. Copy each one to another disk or
another place, keep several, and delete old ones you no longer need: they contain everything, including
contributors' personal data. A simple schedule is a daily backup (for example with cron) that keeps the last seven,
and a weekly copy to an external disk.

A finished backup also tells the app when it ran. Admins see the date on "Manage archive", and a notice if the last
backup is more than three days old (`Backups__WarnAfterDays`). With none recorded, the "Getting started" list says so. Commonage sends no emails, so this
notice is how a failing nightly backup gets noticed.

To restore, for example on a new server with a fresh checkout and your `.env`:

```sh
scripts/restore.sh backups/commonage-20261101-143532
```

It checks the checksums, asks you to type `restore`, stops the app, reads the backup in full (the files into a folder next
to the current ones, the database under another name) and only then replaces the database and all files, and starts the app
again. If the backup cannot be read (a dump from a newer PostgreSQL, a damaged file, a full disk), the archive is left as it was. Logins and setup links from before the backup keep working, as long as `.env` has the same `COMMONAGE_LOGIN_KEY`
(see [Login keys](#login-keys)): a backup does not contain it, on purpose. Restore into the same or a newer version
of Commonage; the app upgrades the database when it starts. This is also how to move an archive to a new server: back
up, copy the folder, restore. Addresses of items, accounts and logins all stay the same. After a restore the backup date
stays as it was on that server, or none is recorded on a new one, until the next backup runs.

`scripts/test-backup-restore.sh` checks the whole cycle: it creates an archive through the web interface, backs it
up, deletes all containers and volumes, restores and compares, and checks that no login key in the database can be read
without `COMMONAGE_LOGIN_KEY`. It runs in CI on every pull request, as its own
Compose project on ports 18080 and 15432, so it can also run next to your own archive.

### A new PostgreSQL version

Now and then a release moves to a new major version of PostgreSQL (18 to 19, for example), which cannot open the data of
the old one. `scripts/update.sh` notices this and handles it, without you doing anything extra. It stops the app, makes
the backup, checks its checksums again, sets the old data aside, starts an empty new database and restores the backup's
database into it; the uploaded files stay as they are. The old database is not deleted: the script only renames its folder
in the `db-data` volume (`/var/lib/postgresql/18/docker` becomes `/var/lib/postgresql/18/kept`), because the new PostgreSQL
image refuses to start next to it. If the new version does not come up, the script renames it back and starts the
previous release on it, so the archive is as it was. The archive is down while this happens, longer than for an ordinary
update, in proportion to the size of the database.

**If the update is interrupted** (the connection drops, the power goes) after the old database was set aside, the file
`.update-in-progress` stays in the folder, and `scripts/update.sh` refuses to do anything else until it is cleared up. It prints
where the old database is and what to do; the short way is:

```sh
sh scripts/update.sh --recover
```

It puts the archive back on the release it was on, with its old database. Nothing is lost: the database is in the volume
and the backup is in the backup folder. The recovery can be run again if it is interrupted too.

**Disk space.** Until you remove the old database, the volume holds the database twice, and the backup is a third copy.
The update checks the free space for the backup, and also the free space of the database volume for the second copy (about
one and a half times the size of the database), and stops before changing anything when it is short.

**The old database holds the archive's data, personal data of contributors included.** Free the space, and the data,
when the archive has run well for a while (a week, say). The update prints this command, with the right version number:

```sh
docker compose run --rm --no-deps --entrypoint rm db -rf /var/lib/postgresql/18
```

This is final. Until then, going back to the previous release later is possible. Stop the archive
(`docker compose stop web db`), check out the previous release (and set `COMMONAGE_VERSION` in `.env` as before), then,
with your two version numbers:

```sh
docker compose run --rm --no-deps --entrypoint sh db -c 'ls /var/lib/postgresql/18; rm -rf /var/lib/postgresql/19/docker'
```

If the listing shows `kept` and no `docker`, run `mv /var/lib/postgresql/18/kept /var/lib/postgresql/18/docker` the same way.
If it shows `docker` as well, a database of the old version was started in between: do not move anything, and restore the
newest backup with `scripts/restore.sh` instead, which also brings the data back, although only as of that backup. Then
`docker compose up -d`. Whatever was added to the archive since the update is not in the old database: restore the newest
backup afterwards (`scripts/restore.sh`) to have it.

An archive that is moved by hand (`git checkout` and `docker compose up`, without the script) does not start: the new
database refuses a volume that holds the old one. Use `scripts/update.sh`.

## Demo archive

`COMMONAGE_DEMO=en` or `COMMONAGE_DEMO=de` in `.env` fills a new, empty archive with made-up content when the app
starts: three collections in the invented town of Lindenau, eight published items with drawn pictures, a draft, an
open contribution link and a contribution waiting for review. Every page then says that it is a demo archive.
Archives that already have a collection are never touched. It is meant for trying Commonage out, showing it to a
group and the [five-task test](usability-test.md); for a real archive, start without it.

## Source code link

Every page links to the source code, as the AGPL requires. It points to the main Commonage repository. If you change
the code, publish your version (for example as a fork) and set `COMMONAGE_SOURCE_URL` in `.env` to its address.

## Ports

The app listens on `127.0.0.1:8080` and PostgreSQL on `127.0.0.1:5432`, reachable only from the server itself. Set
`COMMONAGE_PORT` or `COMMONAGE_DB_PORT` in `.env` to use other ports.
