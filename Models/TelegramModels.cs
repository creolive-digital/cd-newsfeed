using System.ComponentModel.DataAnnotations;

namespace cd_newsfeed.Models;

public sealed class NewsCategory
{
    public int Id { get; set; }
    [MaxLength(80)] public string Name { get; set; } = "Other";
}

public sealed class TelegramChannel
{
    public int Id { get; set; }
    public long TelegramChannelId { get; set; }
    [MaxLength(32)] public string Username { get; set; } = "";
    [MaxLength(200)] public string DisplayName { get; set; } = "";
    [MaxLength(4000)] public string? Description { get; set; }
    [MaxLength(100)] public string? ProfileImagePath { get; set; }
    public int CategoryId { get; set; }
    public NewsCategory Category { get; set; } = null!;
    [MaxLength(12)] public string Language { get; set; } = "Other";
    public bool IsActive { get; set; } = true;
    public bool IsAutoPublishEnabled { get; set; }
    [MaxLength(20)] public string RedistributionPermissionStatus { get; set; } = "Unconfirmed";
    [MaxLength(1000)] public string? PermissionNotes { get; set; }
    public DateTime? PermissionRecordedAtUtc { get; set; }
    public int? PermissionRecordedByUserId { get; set; }
    public int SyncIntervalSeconds { get; set; } = 60;
    public int InitialFetchLimit { get; set; } = 20;
    public int MaxPostsPerSync { get; set; } = 100;
    public int RetentionDays { get; set; } = 30;
    public int DisplayPriority { get; set; }
    public int LastMessageId { get; set; }
    // Backfill cursor prevents a busy channel from skipping messages between polls.
    public int? BackfillOffsetId { get; set; }
    public int? BackfillHighWatermark { get; set; }
    public int ReconcileAfterMessageId { get; set; }
    public DateTime? LastSyncedAtUtc { get; set; }
    public DateTime? LastSuccessfulSyncAtUtc { get; set; }
    public DateTime? NextSyncAtUtc { get; set; }
    public int ConsecutiveFailures { get; set; }
    [MaxLength(500)] public string? LastError { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}

// One Post per single photo or album; existing social relationships use PostId.
public sealed class TelegramPost
{
    public int PostId { get; set; }
    public Post Post { get; set; } = null!;
    public int TelegramChannelId { get; set; }
    public TelegramChannel Channel { get; set; } = null!;
    [MaxLength(50)] public string ImportKey { get; set; } = "";
    public long? GroupedMediaId { get; set; }
    public int TelegramMessageId { get; set; }
    public DateTime ImportedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EditedAtUtc { get; set; }
    public bool IsDeleted { get; set; }
    public bool IsSuppressed { get; set; }
    [MaxLength(64)] public string ContentHash { get; set; } = "";
    public ICollection<TelegramPostMedia> Media { get; set; } = new List<TelegramPostMedia>();
}

public sealed class TelegramPostMedia
{
    public int Id { get; set; }
    public int TelegramPostId { get; set; }
    public TelegramPost TelegramPost { get; set; } = null!;
    public int TelegramChannelId { get; set; }
    public int TelegramMessageId { get; set; }
    [MaxLength(100)] public string FilePath { get; set; } = "";
    [MaxLength(100)] public string ThumbnailPath { get; set; } = "";
    [MaxLength(64)] public string RemotePhotoId { get; set; } = "";
    public string Caption { get; set; } = "";
    public string EntitiesJson { get; set; } = "[]";
    [MaxLength(30)] public string MimeType { get; set; } = "image/webp";
    public int Width { get; set; }
    public int Height { get; set; }
    public long FileSize { get; set; }
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class TelegramSyncState
{
    public int Id { get; set; }
    public bool IsPaused { get; set; }
    public DateTime? FloodWaitUntilUtc { get; set; }
}

public sealed class TelegramSyncHistory
{
    public int Id { get; set; }
    public int? TelegramChannelId { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
    public int ImportedCount { get; set; }
    public bool Success { get; set; }
    [MaxLength(500)] public string? Error { get; set; }
}

public sealed record TelegramChannelRequest(
    string Channel, int CategoryId, string Language = "Other", bool IsActive = true,
    bool IsAutoPublishEnabled = false, string RedistributionPermissionStatus = "Unconfirmed",
    string? PermissionNotes = null, int? SyncIntervalSeconds = null, int? InitialFetchLimit = null,
    int? MaxPostsPerSync = null, int? RetentionDays = null, int DisplayPriority = 0);
public sealed record TelegramPublishingRequest(bool Visible);
public sealed record TelegramPauseRequest(bool IsPaused);
public sealed record NewsCategoryRequest(string Name);
public sealed record TelegramCaptionEntity(string Type, int Offset, int Length, string? Url = null);
