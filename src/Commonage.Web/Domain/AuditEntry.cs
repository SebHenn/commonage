namespace Commonage.Web.Domain;

/// <summary>What happened, recorded in the activity log. Stored by name, so new actions can be added anywhere in the list.</summary>
public enum AuditAction
{
    ItemCreated,
    ItemChanged,
    ItemPublished,
    ItemUnpublished,
    ItemMediaLevelChanged,
    ItemPublicFromChanged,
    ItemDeleted,
    PhotosAdded,
    PhotoDeleted,
    ContributionReceived,
    ContributionAccepted,
    ContributionRejected,
    ContributionWithdrawn,
    ContributorDetailsRemoved,
    CollectionCreated,
    CollectionChanged,
    ContributionLinkCreated,
    ContributionLinkChanged,
    AccountCreated,
    AccountRoleChanged,
    AccountDisabled,
    AccountEnabled,
    AccountDeleted,
    SetupLinkCreated,
    PasswordChanged,
    ArchiveExported,
    ArchiveExportedWithPersonalData,
    ItemMovedToBin,
    ItemRestored,
    ItemPurged,
    PhotoMovedToBin,
    PhotoRestored,
    PhotoPurged,
    SettingsChanged,
    RestoreTested,
    ContributorDetailsChanged,
    PhotosArranged,
    TwoFactorEnabled,
    TwoFactorDisabled,
    TwoFactorTurnedOff,
    RecoveryCodesCreated,
    RecoveryCodeUsed,
    ItemMovedToBinAfterKeptTime,
    ActivityLogShortened,
    PreviewRetried,
    TagChanged,
    TagsMerged,
    TagDeleted,
    UnusedTagsDeleted,
    CollectionMoved,
    CollectionDeleted,
    VisitorNoteReceived,
    VisitorNoteHandled,
    VisitorNoteReopened,
    VisitorNoteDetailsRemoved,
    VisitorNoteDeleted,
    ItemsImported,
    AccountNameChanged,
    ItemFieldRestored,
    ArchiveImported,
    CollectionCreatedByImport,
    ImportPhotosMissing,
    StoryCreated,
    StoryChanged,
    StoryPublished,
    StoryUnpublished,
    StoryItemAdded,
    StoryItemRemoved,
    StoryBlocksArranged,
    StoriesArranged,
    StoryMovedToBin,
    StoryRestored,
    StoryDeleted,
    StoryPurged,
    PersonCreated,
    PersonChanged,
    PersonDisclosureChanged,
    PersonNameAdded,
    PersonNameRemoved,
    PersonLinked,
    PersonUnlinked,
    PeopleMerged,
    PersonItemsMoved,
    PersonMovedToBin,
    PersonRestored,
    PersonDeleted,
    PersonPurged,
    PersonTagsConverted,
    PeopleImported,
    TilesRetried,
    UnclaimedFilesDeleted,
    ErasureRepeated,
}

/// <summary>
/// One line of the activity log: who did what, and when. Entries are never changed by the app, and only deleted once they
/// are older than an admin chose to keep them (<see cref="ArchiveSettings.ActivityLogKeptYears"/>), which itself leaves an entry.
/// They hold no contributor details, so removing a contributor's personal data never has to touch the log.
/// </summary>
public class AuditEntry
{
    public const int SubjectMaxLength = 300;

    public long Id { get; set; }
    public DateTime At { get; set; }

    /// <summary>The account that acted, or null for contributors and for what the archive does by itself.</summary>
    public string? UserId { get; set; }

    /// <summary>The account's name at the time, kept when the account is deleted later.</summary>
    public string? UserName { get; set; }

    public AuditAction Action { get; set; }

    /// <summary>The item concerned, if any. Set to null when the item is deleted; <see cref="Subject"/> keeps its title.</summary>
    public int? ArchiveItemId { get; set; }
    public ArchiveItem? ArchiveItem { get; set; }

    /// <summary>The story concerned, if any. Set to null when the story is deleted; <see cref="Subject"/> keeps its title.</summary>
    public int? StoryId { get; set; }
    public Story? Story { get; set; }

    /// <summary>The person concerned, if any. Set to null when the person is deleted. The log keeps the id and never the name: the line shows the current name to curators.</summary>
    public int? PersonId { get; set; }
    public Person? Person { get; set; }

    /// <summary>What the action was about, as it was called at the time: an item's or collection's title, an account name.</summary>
    public string? Subject { get; set; }
}
