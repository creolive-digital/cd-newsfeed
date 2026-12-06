using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using cd_newsfeed.Data;
using cd_newsfeed.Models;

namespace cd_newsfeed.Services;

public sealed class TelegramNewsUpdaterService(
    IServiceScopeFactory scopes, ITelegramGateway gateway, ITelegramMediaStorage storage,
    IOptions<TelegramOptions> settings, ILogger<TelegramNewsUpdaterService> logger) : BackgroundService
{
    // Administrative mutations and cleanup take the same lock as sync, avoiding permission/deletion races.
    public SemaphoreSlim OperationLock { get; } = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _pending = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, int[]> _updateHints = new();
    public bool QueueSync(int id) => _pending.TryAdd(id, 0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Value.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var nextCleanup = DateTime.UtcNow.AddMinutes(5);
        try
        {
            do
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var state = await db.TelegramSyncStates.AsNoTracking().SingleAsync(stoppingToken);
                    if (state.FloodWaitUntilUtc > DateTime.UtcNow) continue;
                    foreach (var hint in gateway.DrainUpdateHints()) _updateHints[hint.ChannelId] = hint.MessageIds;
                    var changedIds = await db.TelegramChannels.Where(c => _updateHints.Keys.ToArray().Contains(c.TelegramChannelId)).Select(c => c.Id).ToListAsync(stoppingToken);
                    var ids = await db.TelegramChannels.AsNoTracking()
                        .Where(c => c.IsActive && c.RedistributionPermissionStatus == "Authorized" && (c.NextSyncAtUtc == null || c.NextSyncAtUtc <= DateTime.UtcNow))
                        .OrderByDescending(c => c.DisplayPriority).Select(c => c.Id).ToListAsync(stoppingToken);
                    var manualIds = _pending.Keys.ToArray();
                    foreach (var id in (state.IsPaused ? manualIds : ids.Concat(changedIds).Concat(manualIds)).Distinct())
                    {
                        _pending.TryRemove(id, out _);
                        await SyncChannelAsync(id, stoppingToken);
                        // Flood waits apply to the dedicated account, not just one channel.
                        using var check = scopes.CreateScope();
                        if (await check.ServiceProvider.GetRequiredService<AppDbContext>().TelegramSyncStates.AnyAsync(s => s.FloodWaitUntilUtc > DateTime.UtcNow, stoppingToken)) break;
                    }
                    if (DateTime.UtcNow >= nextCleanup)
                    {
                        await CleanupAsync(stoppingToken);
                        nextCleanup = DateTime.UtcNow.AddHours(1);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { logger.LogWarning("Telegram scheduler failed ({ErrorType}); retrying independently of RSS.", ex.GetType().Name); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public async Task<int> SyncChannelAsync(int id, CancellationToken ct)
    {
        await OperationLock.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var channel = await db.TelegramChannels.Include(c => c.Category).SingleOrDefaultAsync(c => c.Id == id, ct);
            if (!settings.Value.Enabled || channel == null || !channel.IsActive || channel.RedistributionPermissionStatus != "Authorized") return 0;
            var state = await db.TelegramSyncStates.SingleAsync(ct);
            if (state.FloodWaitUntilUtc > DateTime.UtcNow) return 0;
            var history = new TelegramSyncHistory { TelegramChannelId = id };
            db.TelegramSyncHistory.Add(history);
            await db.SaveChangesAsync(ct);
            var imported = 0;
            try
            {
                var remote = await gateway.ResolveAsync(channel.Username, ct);
                if (remote.Id != channel.TelegramChannelId) throw new InvalidDataException("Channel identity changed. Re-register and approve this source.");
                if (remote.IsProtected)
                {
                    foreach (var item in await db.TelegramPosts.Include(p => p.Post).Where(p => p.TelegramChannelId == id).ToListAsync(ct)) item.Post.Status = "Hidden";
                    channel.IsActive = false;
                    throw new InvalidDataException("Telegram source now restricts redistribution. Imported stories were hidden.");
                }
                channel.DisplayName = remote.Title[..Math.Min(remote.Title.Length, 200)];
                channel.Description = remote.Description;
                // Profile images are only downloaded after source permission has been verified.
                if (remote.Photo != null && channel.ProfileImagePath == null)
                {
                    try
                    {
                        var avatar = await storage.StoreAsync((stream, token) => gateway.DownloadProfilePhotoAsync(remote, stream, token), ct);
                        channel.ProfileImagePath = avatar.FileName;
                    }
                    catch (InvalidDataException) { /* Avatar is optional. News images still receive full validation. */ }
                }

                var messages = new List<TelegramRemoteMessage>();
                var initial = channel.LastMessageId == 0 && channel.BackfillOffsetId == null;
                var offset = channel.BackfillOffsetId ?? 0;
                var highWatermark = channel.BackfillHighWatermark ?? channel.LastMessageId;
                var reachedEnd = false;
                for (var pageNumber = 0; pageNumber < Math.Clamp(settings.Value.MaxHistoryPagesPerSync, 1, 100); pageNumber++)
                {
                    var page = await gateway.ReadHistoryAsync(remote, offset, channel.LastMessageId, ct);
                    highWatermark = Math.Max(highWatermark, page.NewestId);
                    messages.AddRange(page.Messages.Where(m => m.Id > channel.LastMessageId));
                    offset = page.OldestId;
                    reachedEnd = !page.HasMore || offset == 0 || offset <= channel.LastMessageId;
                    var eligibleCount = GroupEligible(messages).Count;
                    if (reachedEnd || eligibleCount >= (initial ? channel.InitialFetchLimit : channel.MaxPostsPerSync)) break;
                }
                // Allow time for a newly published album to finish arriving before advancing its cursor.
                if (messages.Any(m => m.GroupedId != null && m.PublishedAtUtc > DateTime.UtcNow.AddSeconds(-10)))
                    throw new InvalidDataException("A media album is still arriving; retrying on the next poll.");

                // Fetch neighboring messages for albums crossing page boundaries (Telegram albums contain <=10 messages).
                foreach (var group in messages.Where(m => m.GroupedId != null).GroupBy(m => m.GroupedId).ToArray())
                {
                    var lower = Math.Max(1, group.Min(m => m.Id) - 10);
                    var upper = group.Max(m => m.Id) + 10;
                    var neighbors = await gateway.ReadMessagesAsync(remote, Enumerable.Range(lower, upper - lower + 1).ToArray(), ct);
                    messages.AddRange(neighbors.Where(m => m.GroupedId == group.Key));
                }
                messages = messages.DistinctBy(m => m.Id).ToList();
                var groups = GroupEligible(messages);
                var limit = initial ? channel.InitialFetchLimit : channel.MaxPostsPerSync;
                foreach (var group in groups.OrderByDescending(g => g.Max(m => m.Id)).Take(limit))
                    imported += await UpsertAsync(db, channel, group, ct);

                // A bounded catch-up scans backwards. Only commit the high watermark once all pages are handled.
                // If more groups than the limit were fetched, continue at the oldest processed group.
                var processed = groups.OrderByDescending(g => g.Max(m => m.Id)).Take(limit).ToArray();
                if (!initial && groups.Count > limit)
                {
                    offset = processed.Min(g => g.Min(m => m.Id));
                    reachedEnd = false;
                }
                if (initial || reachedEnd)
                {
                    channel.LastMessageId = highWatermark;
                    channel.BackfillOffsetId = null;
                    channel.BackfillHighWatermark = null;
                }
                else { channel.BackfillOffsetId = offset; channel.BackfillHighWatermark = highWatermark; }

                if (_updateHints.TryRemove(channel.TelegramChannelId, out var hintedIds))
                    await ReconcileAsync(db, channel, remote, ct, hintedIds);
                await ReconcileAsync(db, channel, remote, ct);
                channel.ConsecutiveFailures = 0;
                channel.LastError = null;
                channel.LastSuccessfulSyncAtUtc = DateTime.UtcNow;
                channel.NextSyncAtUtc = DateTime.UtcNow.AddSeconds(channel.SyncIntervalSeconds);
                history.Success = true;
                history.ImportedCount = imported;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                channel.ConsecutiveFailures++;
                var waitSeconds = ex is TelegramFloodWaitException flood ? flood.Seconds : Math.Min(3600, 15 * (int)Math.Pow(2, Math.Min(channel.ConsecutiveFailures, 8)));
                if (ex is TelegramFloodWaitException) state.FloodWaitUntilUtc = DateTime.UtcNow.AddSeconds(waitSeconds);
                channel.NextSyncAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(channel.SyncIntervalSeconds, waitSeconds));
                channel.LastError = ex switch
                {
                    TelegramFloodWaitException => $"Telegram rate limit. Retry after {waitSeconds} seconds.",
                    TelegramAuthenticationRequiredException => "Authentication required. Stop the service and run --telegram-auth on the server.",
                    InvalidDataException => ex.Message[..Math.Min(ex.Message.Length, 500)],
                    _ => "Telegram connection or import failed. Check source access and session health; the channel will retry automatically."
                };
                history.Error = channel.LastError;
                logger.LogWarning("Telegram channel {ChannelId} synchronization failed ({ErrorType}); retry scheduled at {NextSyncAtUtc}.", id, ex.GetType().Name, channel.NextSyncAtUtc);
            }
            channel.LastSyncedAtUtc = DateTime.UtcNow;
            channel.UpdatedAtUtc = DateTime.UtcNow;
            channel.Version = Guid.NewGuid();
            history.CompletedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return imported;
        }
        finally { OperationLock.Release(); }
    }

    public static List<List<TelegramRemoteMessage>> GroupEligible(IEnumerable<TelegramRemoteMessage> messages) => messages
        .GroupBy(m => m.GroupedId.HasValue ? $"a:{m.GroupedId}" : $"m:{m.Id}")
        .Where(g => g.All(m => !m.IsProtected && m.Photo != null && m.PhotoId != null) && g.Any(m => !string.IsNullOrWhiteSpace(m.Caption)))
        .Select(g => g.OrderBy(m => m.Id).ToList()).ToList();

    private async Task<int> UpsertAsync(AppDbContext db, TelegramChannel channel, List<TelegramRemoteMessage> group, CancellationToken ct)
    {
        if (group.Min(m => m.PublishedAtUtc) < DateTime.UtcNow.AddDays(-channel.RetentionDays)) return 0;
        var first = group[0];
        var key = first.GroupedId.HasValue ? $"a:{first.GroupedId}" : $"m:{first.Id}";
        var item = await db.TelegramPosts.Include(p => p.Post).Include(p => p.Media).SingleOrDefaultAsync(p => p.TelegramChannelId == channel.Id && p.ImportKey == key, ct);
        if (item is { IsDeleted: true } or { IsSuppressed: true }) return 0;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(group.Select(m => new { m.Id, m.Caption, m.PhotoId, m.Entities })))));
        if (item?.ContentHash == hash) return 0;
        var isNew = item == null;
        if (item == null)
        {
            item = new TelegramPost
            {
                TelegramChannelId = channel.Id, ImportKey = key, TelegramMessageId = first.Id,
                GroupedMediaId = first.GroupedId,
                Post = new Post { FeedType = "Latest", IsAutoNews = true, CreatedAt = first.PublishedAtUtc,
                    Status = settings.Value.EnableAutomaticPublishing && channel.IsAutoPublishEnabled ? "Approved" : "Pending" }
            };
        }
        // Download and validate the whole group before attaching any new database records.
        var prepared = new List<(TelegramRemoteMessage Message, StoredTelegramImage? Image)>();
        foreach (var message in group)
        {
            var existing = item.Media.SingleOrDefault(m => m.TelegramMessageId == message.Id);
            StoredTelegramImage? image = null;
            if (existing?.RemotePhotoId != message.PhotoId)
            {
                var cached = await db.TelegramPostMedia.AsNoTracking().FirstOrDefaultAsync(m => m.RemotePhotoId == message.PhotoId, ct);
                image = cached != null && File.Exists(storage.GetPath(cached.FilePath)) && File.Exists(storage.GetPath(cached.ThumbnailPath))
                    ? new StoredTelegramImage(cached.FilePath, cached.ThumbnailPath, cached.MimeType, cached.Width, cached.Height, cached.FileSize)
                    : await storage.StoreAsync((stream, token) => gateway.DownloadPhotoAsync(message.Photo!, stream, token), ct);
            }
            prepared.Add((message, image));
        }
        if (isNew) db.TelegramPosts.Add(item);
        foreach (var (message, image) in prepared)
        {
            var media = item.Media.SingleOrDefault(m => m.TelegramMessageId == message.Id);
            if (media == null)
            {
                media = new TelegramPostMedia { TelegramChannelId = channel.Id, TelegramMessageId = message.Id };
                item.Media.Add(media);
            }
            if (image != null)
            {
                media.FilePath = image.FileName; media.ThumbnailPath = image.ThumbnailName; media.MimeType = image.MimeType;
                media.Width = image.Width; media.Height = image.Height; media.FileSize = image.FileSize;
            }
            media.RemotePhotoId = message.PhotoId!;
            media.Caption = message.Caption;
            media.EntitiesJson = JsonSerializer.Serialize(message.Entities);
            media.SortOrder = message.Id;
        }
        foreach (var removed in item.Media.Where(m => group.All(g => g.Id != m.TelegramMessageId)).ToList()) db.TelegramPostMedia.Remove(removed);
        item.ContentHash = hash;
        item.TelegramMessageId = first.Id;
        item.EditedAtUtc = isNew ? null : DateTime.UtcNow;
        item.Post.SinhalaTitle = channel.DisplayName;
        item.Post.SinhalaSummary = string.Join("\n\n", group.Where(m => m.Caption.Length > 0).Select(m => m.Caption));
        item.Post.SinhalaContent = item.Post.SinhalaSummary;
        item.Post.Source = channel.DisplayName;
        item.Post.Tag = "#Latest";
        item.Post.Link = $"https://t.me/{channel.Username}/{first.Id}";
        item.Post.ImageUrl = $"/api/news/media/{item.Media.OrderBy(m => m.SortOrder).First().FilePath}";
        // Source edits always return to moderation, unless explicitly configured for auto publishing.
        if (!isNew && item.Post.Status == "Approved" && !(settings.Value.EnableAutomaticPublishing && channel.IsAutoPublishEnabled)) item.Post.Status = "Pending";
        await db.SaveChangesAsync(ct);
        return isNew ? 1 : 0;
    }

    private async Task ReconcileAsync(AppDbContext db, TelegramChannel channel, TelegramRemoteChannel remote, CancellationToken ct, int[]? priorityIds = null)
    {
        var ids = priorityIds ?? await db.TelegramPostMedia.Where(m => m.TelegramChannelId == channel.Id && m.TelegramMessageId > channel.ReconcileAfterMessageId)
            .OrderBy(m => m.TelegramMessageId).Take(Math.Clamp(settings.Value.ReconcileBatchSize, 1, 100)).Select(m => m.TelegramMessageId).ToArrayAsync(ct);
        if (ids.Length == 0) { if (priorityIds == null) channel.ReconcileAfterMessageId = 0; return; }
        var current = await gateway.ReadMessagesAsync(remote, ids, ct);
        // Fetch all album members for any item touched by this reconciliation batch.
        var postIds = await db.TelegramPostMedia.Where(m => m.TelegramChannelId == channel.Id && ids.Contains(m.TelegramMessageId)).Select(m => m.TelegramPostId).Distinct().ToArrayAsync(ct);
        foreach (var postId in postIds)
        {
            var item = await db.TelegramPosts.Include(p => p.Post).Include(p => p.Media).SingleAsync(p => p.PostId == postId, ct);
            if (item.IsDeleted || item.IsSuppressed) continue;
            var members = item.Media.Select(m => m.TelegramMessageId).ToArray();
            var latest = members.All(ids.Contains) ? current.Where(m => members.Contains(m.Id)).ToArray() : (await gateway.ReadMessagesAsync(remote, members, ct)).ToArray();
            var eligible = GroupEligible(latest).SingleOrDefault();
            if (eligible == null)
            {
                item.IsDeleted = latest.Length == 0;
                item.Post.Status = "Hidden";
                if (item.IsDeleted) db.TelegramPostMedia.RemoveRange(item.Media);
            }
            else await UpsertAsync(db, channel, eligible, ct);
        }
        if (priorityIds == null) channel.ReconcileAfterMessageId = ids.Max();
    }

    public async Task<int> CleanupAsync(CancellationToken ct)
    {
        await OperationLock.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var channels = await db.TelegramChannels.AsNoTracking().ToListAsync(ct);
            foreach (var channel in channels)
            {
                var cutoff = DateTime.UtcNow.AddDays(-channel.RetentionDays);
                var expired = await db.TelegramPosts.Include(p => p.Post).Include(p => p.Media).Where(p => p.TelegramChannelId == channel.Id && p.Post.CreatedAt < cutoff).ToListAsync(ct);
                foreach (var post in expired)
                {
                    post.Post.Status = "Archived"; post.IsDeleted = true;
                    db.TelegramPostMedia.RemoveRange(post.Media);
                }
            }
            var oldHistory = await db.TelegramSyncHistory.Where(h => h.StartedAtUtc < DateTime.UtcNow.AddDays(-30)).ToListAsync(ct);
            db.TelegramSyncHistory.RemoveRange(oldHistory);
            await db.SaveChangesAsync(ct);
            var retained = (await db.TelegramPostMedia.Select(m => new { m.FilePath, m.ThumbnailPath }).ToListAsync(ct))
                .SelectMany(m => new[] { m.FilePath, m.ThumbnailPath }).Concat(channels.Select(c => c.ProfileImagePath).OfType<string>()).ToHashSet(StringComparer.Ordinal);
            return await storage.CleanupAsync(retained, ct);
        }
        finally { OperationLock.Release(); }
    }
}
