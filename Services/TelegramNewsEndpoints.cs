using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using cd_newsfeed.Data;
using cd_newsfeed.Models;

namespace cd_newsfeed.Services;

public static class TelegramNewsEndpoints
{
    public static IQueryable<TelegramPost> PublicItems(AppDbContext db) => db.TelegramPosts.AsNoTracking()
        .Where(p => p.Post.Status == "Approved" && !p.IsDeleted && !p.IsSuppressed && p.Channel.IsActive &&
            p.Channel.RedistributionPermissionStatus == "Authorized" && p.Post.CreatedAt >= DateTime.UtcNow.AddDays(-p.Channel.RetentionDays));

    public static void MapTelegramNews(this WebApplication app)
    {
        app.MapGet("/api/news/categories", async (AppDbContext db, CancellationToken ct) => Results.Ok(await db.NewsCategories.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct)));
        app.MapGet("/api/news/sources", async (AppDbContext db, CancellationToken ct) => Results.Ok(await db.TelegramChannels.AsNoTracking()
            .Where(c => c.IsActive && c.RedistributionPermissionStatus == "Authorized").OrderByDescending(c => c.DisplayPriority).ThenBy(c => c.DisplayName)
            .Select(c => new { c.Id, c.Username, c.DisplayName, c.CategoryId, c.Language, ProfileImageUrl = c.ProfileImagePath == null ? null : "/api/news/media/" + c.ProfileImagePath }).ToListAsync(ct)));
        app.MapGet("/api/news/latest", LatestAsync);
        app.MapGet("/api/news/latest/{id:int}", async (int id, AppDbContext db, HttpContext context, CancellationToken ct) =>
        {
            var item = await IncludeItems(PublicItems(db)).SingleOrDefaultAsync(p => p.PostId == id, ct);
            if (item == null) return Results.NotFound();
            return Results.Ok((await ProjectAsync([item], db, context, ct)).Single());
        });
        app.MapGet("/api/news/media/{fileName}", async (string fileName, AppDbContext db, ITelegramMediaStorage storage, HttpContext context, CancellationToken ct) =>
        {
            var path = storage.GetPath(fileName);
            if (path == null || !File.Exists(path)) return Results.NotFound();
            var isAdmin = context.User.IsInRole("Admin") && int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) &&
                await db.Users.AnyAsync(u => u.Id == userId && u.IsActive && u.Role == "Admin", ct);
            var visible = PublicItems(db);
            var referenced = await visible.AnyAsync(p => p.Media.Any(m => m.FilePath == fileName || m.ThumbnailPath == fileName) || p.Channel.ProfileImagePath == fileName, ct);
            if (!referenced && (!isAdmin || !await db.TelegramPostMedia.AnyAsync(m => m.FilePath == fileName || m.ThumbnailPath == fileName, ct) &&
                !await db.TelegramChannels.AnyAsync(c => c.ProfileImagePath == fileName, ct))) return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
            return Results.File(path, fileName.EndsWith(".webp", StringComparison.Ordinal) ? "image/webp" : "image/png");
        });

        var admin = app.MapGroup("/api/admin/telegram").RequireAuthorization("AdminOnly").RequireRateLimiting("telegram-admin");
        admin.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var db = context.RequestServices.GetRequiredService<AppDbContext>();
            if (!int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || !await db.Users.AnyAsync(u => u.Id == userId && u.IsActive && u.Role == "Admin", context.RequestAborted))
                return Results.Forbid();
            context.Response.Headers.CacheControl = "no-store";
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                var origin = context.Request.Headers.Origin.ToString();
                var expectedOrigin = $"{context.Request.Scheme}://{context.Request.Host}";
                if (context.Request.Headers["X-Telegram-Admin"] != "1" || origin.Length > 0 && !string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase) ||
                    context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
                    return Results.Json(new { message = "A same-origin administrator request is required." }, statusCode: 403);
                var path = context.Request.Path.Value ?? "";
                if (path.EndsWith("/test", StringComparison.Ordinal) || path.EndsWith("/reconnect", StringComparison.Ordinal) ||
                    path.EndsWith("/sync", StringComparison.Ordinal) || path.EndsWith("/channels", StringComparison.Ordinal))
                {
                    var cooldown = await db.TelegramSyncStates.Select(s => s.FloodWaitUntilUtc).SingleAsync(context.RequestAborted);
                    if (cooldown > DateTime.UtcNow) return Results.Json(new { message = "Telegram account is in a rate-limit cooldown. Retry after " + cooldown.Value.ToString("O") }, statusCode: 429);
                }
            }
            try { return await next(invocation); }
            catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { message = "The source changed during this request. Refresh and try again." }); }
            catch (DbUpdateException) { return Results.Conflict(new { message = "A source or category with that identity already exists or is in use." }); }
            catch (TelegramFloodWaitException ex)
            {
                var state = await db.TelegramSyncStates.SingleAsync(context.RequestAborted);
                state.FloodWaitUntilUtc = DateTime.UtcNow.AddSeconds(ex.Seconds);
                await db.SaveChangesAsync(context.RequestAborted);
                return Results.Json(new { message = $"Telegram rate limit. Retry after {ex.Seconds} seconds." }, statusCode: 429);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception) { return Results.Json(new { message = "Telegram operation unavailable. Check configuration, session health and source access on the server." }, statusCode: 503); }
        });
        admin.MapGet("/channels", async (AppDbContext db, CancellationToken ct) => Results.Ok(await db.TelegramChannels.AsNoTracking().OrderByDescending(c => c.DisplayPriority).ThenBy(c => c.DisplayName)
            .Select(c => new { c.Id, c.TelegramChannelId, c.Username, c.DisplayName, c.Description, c.CategoryId, c.Language, c.IsActive, c.IsAutoPublishEnabled,
                c.RedistributionPermissionStatus, c.PermissionNotes, c.PermissionRecordedAtUtc, c.SyncIntervalSeconds, c.InitialFetchLimit, c.MaxPostsPerSync, c.RetentionDays,
                c.DisplayPriority, c.LastMessageId, c.LastSyncedAtUtc, c.LastSuccessfulSyncAtUtc, c.NextSyncAtUtc, c.LastError, c.ConsecutiveFailures }).ToListAsync(ct)));
        admin.MapPost("/channels", async (TelegramChannelRequest request, AppDbContext db, ITelegramGateway gateway, TelegramNewsUpdaterService updater,
            IOptions<TelegramOptions> options, HttpContext context, CancellationToken ct) =>
        {
            var username = TelegramChannelInput.Normalize(request.Channel);
            Validate(request, options.Value);
            if (!await db.NewsCategories.AnyAsync(c => c.Id == request.CategoryId, ct)) return Results.BadRequest(new { message = "Choose an existing category." });
            if (await db.TelegramChannels.AnyAsync(c => c.Username == username, ct)) return Results.Conflict(new { message = "Channel already registered." });
            await updater.OperationLock.WaitAsync(ct);
            try
            {
                var resolved = await gateway.ResolveAsync(username, ct);
                if (resolved.IsProtected) return Results.BadRequest(new { message = "This channel protects content against redistribution." });
                if (await db.TelegramChannels.AnyAsync(c => c.TelegramChannelId == resolved.Id, ct)) return Results.Conflict(new { message = "This Telegram channel is already registered under its stable identity." });
                var source = new TelegramChannel { Username = resolved.Username, TelegramChannelId = resolved.Id, DisplayName = resolved.Title[..Math.Min(resolved.Title.Length, 200)], Description = resolved.Description };
                Apply(source, request, options.Value, context);
                db.TelegramChannels.Add(source);
                await db.SaveChangesAsync(ct);
                return Results.Created($"/api/admin/telegram/channels/{source.Id}", new { source.Id, source.Username, source.DisplayName });
            }
            finally { updater.OperationLock.Release(); }
        });
        admin.MapPut("/channels/{id:int}", async (int id, TelegramChannelRequest request, AppDbContext db, ITelegramGateway gateway, TelegramNewsUpdaterService updater,
            IOptions<TelegramOptions> options, HttpContext context, CancellationToken ct) =>
        {
            var username = TelegramChannelInput.Normalize(request.Channel);
            Validate(request, options.Value);
            if (!await db.NewsCategories.AnyAsync(c => c.Id == request.CategoryId, ct)) return Results.BadRequest(new { message = "Choose an existing category." });
            await updater.OperationLock.WaitAsync(ct);
            try
            {
                var source = await db.TelegramChannels.SingleOrDefaultAsync(c => c.Id == id, ct);
                if (source == null) return Results.NotFound();
                if (source.Username != username)
                {
                    var resolved = await gateway.ResolveAsync(username, ct);
                    if (resolved.Id != source.TelegramChannelId || resolved.IsProtected) return Results.BadRequest(new { message = "Use the same public channel identity. Register a different channel separately." });
                    source.Username = resolved.Username;
                }
                Apply(source, request, options.Value, context);
                if (!source.IsActive || source.RedistributionPermissionStatus != "Authorized")
                    foreach (var post in await db.TelegramPosts.Include(p => p.Post).Where(p => p.TelegramChannelId == id).ToListAsync(ct)) post.Post.Status = "Hidden";
                await db.SaveChangesAsync(ct);
                return Results.Ok(new { source.Id, source.Username });
            }
            finally { updater.OperationLock.Release(); }
        });
        admin.MapDelete("/channels/{id:int}", async (int id, AppDbContext db, TelegramNewsUpdaterService updater, CancellationToken ct) =>
        {
            await updater.OperationLock.WaitAsync(ct);
            try
            {
                var source = await db.TelegramChannels.SingleOrDefaultAsync(c => c.Id == id, ct);
                if (source == null) return Results.NotFound();
                source.IsActive = false; source.IsAutoPublishEnabled = false; source.RedistributionPermissionStatus = "Denied";
                source.ProfileImagePath = null; source.Version = Guid.NewGuid();
                foreach (var post in await db.TelegramPosts.Include(p => p.Post).Include(p => p.Media).Where(p => p.TelegramChannelId == id).ToListAsync(ct)) Suppress(post, db);
                await db.SaveChangesAsync(ct);
                return Results.Ok(new { message = "Source retired and its content removed. Identity tombstones are retained to prevent reimport." });
            }
            finally { updater.OperationLock.Release(); }
        });
        admin.MapPost("/channels/{id:int}/test", async (int id, AppDbContext db, ITelegramGateway gateway, TelegramNewsUpdaterService updater, CancellationToken ct) =>
        {
            await updater.OperationLock.WaitAsync(ct);
            try
            {
                var channel = await db.TelegramChannels.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
                if (channel == null) return Results.NotFound();
                var resolved = await gateway.ResolveAsync(channel.Username, ct);
                return Results.Ok(new { success = resolved.Id == channel.TelegramChannelId && !resolved.IsProtected, resolved.Title, isProtected = resolved.IsProtected });
            }
            finally { updater.OperationLock.Release(); }
        });
        admin.MapPost("/channels/{id:int}/sync", async (int id, AppDbContext db, TelegramNewsUpdaterService updater, IOptions<TelegramOptions> options, CancellationToken ct) =>
        {
            if (!options.Value.Enabled || !await db.TelegramChannels.AnyAsync(c => c.Id == id && c.IsActive && c.RedistributionPermissionStatus == "Authorized", ct))
                return Results.Conflict(new { message = "Enable Telegram and approve an active source before synchronization." });
            updater.QueueSync(id);
            return Results.Accepted(value: new { message = "Synchronization queued." });
        });
        admin.MapPost("/sync", async (AppDbContext db, TelegramNewsUpdaterService updater, IOptions<TelegramOptions> options, CancellationToken ct) =>
        {
            if (!options.Value.Enabled) return Results.Conflict(new { message = "Telegram is disabled in server configuration." });
            foreach (var id in await db.TelegramChannels.Where(c => c.IsActive && c.RedistributionPermissionStatus == "Authorized").Select(c => c.Id).ToListAsync(ct)) updater.QueueSync(id);
            return Results.Accepted(value: new { message = "Synchronization queued for approved sources." });
        });
        admin.MapPut("/pause", async (TelegramPauseRequest request, AppDbContext db, CancellationToken ct) =>
        {
            var state = await db.TelegramSyncStates.SingleAsync(ct); state.IsPaused = request.IsPaused;
            await db.SaveChangesAsync(ct); return Results.Ok(new { state.IsPaused });
        });
        admin.MapPost("/reconnect", async (ITelegramGateway gateway, TelegramNewsUpdaterService updater, CancellationToken ct) =>
        {
            await updater.OperationLock.WaitAsync(ct);
            try { await gateway.ReconnectAsync(ct); return Results.Ok(gateway.Status); }
            finally { updater.OperationLock.Release(); }
        });
        admin.MapGet("/status", StatusAsync);
        admin.MapGet("/sync-history", async (AppDbContext db, CancellationToken ct, int? channelId = null, int page = 1, int pageSize = 30) =>
        {
            page = Math.Clamp(page, 1, 100000); pageSize = Math.Clamp(pageSize, 1, 100);
            var query = db.TelegramSyncHistory.AsNoTracking().Where(h => !channelId.HasValue || h.TelegramChannelId == channelId);
            var total = await query.CountAsync(ct);
            return Results.Ok(new { items = await query.OrderByDescending(h => h.StartedAtUtc).ThenByDescending(h => h.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct), total, page, pageSize });
        });
        admin.MapGet("/posts", async (AppDbContext db, HttpContext context, CancellationToken ct, string? status = null, int? channelId = null, int page = 1, int pageSize = 20) =>
        {
            page = Math.Clamp(page, 1, 100000); pageSize = Math.Clamp(pageSize, 1, 50);
            var query = db.TelegramPosts.AsNoTracking().Where(p => (status == null || p.Post.Status == status) && (!channelId.HasValue || p.TelegramChannelId == channelId));
            var total = await query.CountAsync(ct);
            var items = await IncludeItems(query).OrderByDescending(p => p.ImportedAtUtc).ThenByDescending(p => p.PostId).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
            return Results.Ok(new { items = await ProjectAsync(items, db, context, ct), total, page, pageSize });
        });
        admin.MapPatch("/posts/{id:int}/visibility", async (int id, TelegramPublishingRequest request, AppDbContext db, TelegramNewsUpdaterService updater, CancellationToken ct) =>
        {
            await updater.OperationLock.WaitAsync(ct);
            try
            {
                var post = await IncludeItems(db.TelegramPosts).SingleOrDefaultAsync(p => p.PostId == id, ct);
                if (post == null) return Results.NotFound();
                if (request.Visible && (post.IsDeleted || post.IsSuppressed || !post.Channel.IsActive || post.Channel.RedistributionPermissionStatus != "Authorized" || post.Media.Count == 0 || post.Post.CreatedAt < DateTime.UtcNow.AddDays(-post.Channel.RetentionDays)))
                    return Results.Conflict(new { message = "Publishing requires a retained, authorized source with valid media and no takedown or source deletion." });
                post.Post.Status = request.Visible ? "Approved" : "Hidden";
                await db.SaveChangesAsync(ct); return Results.Ok(new { post.PostId, post.Post.Status });
            }
            finally { updater.OperationLock.Release(); }
        });
        admin.MapDelete("/posts/{id:int}", async (int id, AppDbContext db, TelegramNewsUpdaterService updater, CancellationToken ct) =>
        {
            await updater.OperationLock.WaitAsync(ct);
            try
            {
                var post = await IncludeItems(db.TelegramPosts).SingleOrDefaultAsync(p => p.PostId == id, ct);
                if (post == null) return Results.NotFound();
                Suppress(post, db); await db.SaveChangesAsync(ct); return Results.Ok(new { message = "Content removed and suppressed from future imports." });
            }
            finally { updater.OperationLock.Release(); }
        });
        admin.MapPost("/cleanup", async (TelegramNewsUpdaterService updater, CancellationToken ct) => Results.Ok(new { removedFiles = await updater.CleanupAsync(ct) }));
        admin.MapPost("/categories", async (NewsCategoryRequest request, AppDbContext db, CancellationToken ct) =>
        {
            var name = CategoryName(request.Name);
            var category = new NewsCategory { Name = name }; db.NewsCategories.Add(category); await db.SaveChangesAsync(ct);
            return Results.Created($"/api/news/categories/{category.Id}", category);
        });
        admin.MapPut("/categories/{id:int}", async (int id, NewsCategoryRequest request, AppDbContext db, CancellationToken ct) =>
        {
            var category = await db.NewsCategories.SingleOrDefaultAsync(c => c.Id == id, ct);
            if (category == null) return Results.NotFound();
            category.Name = CategoryName(request.Name); await db.SaveChangesAsync(ct); return Results.Ok(category);
        });
        admin.MapDelete("/categories/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            if (await db.TelegramChannels.AnyAsync(c => c.CategoryId == id, ct)) return Results.Conflict(new { message = "Assign sources to another category first." });
            var category = await db.NewsCategories.SingleOrDefaultAsync(c => c.Id == id, ct);
            if (category == null) return Results.NotFound();
            db.NewsCategories.Remove(category); await db.SaveChangesAsync(ct); return Results.NoContent();
        });
    }

    private static string CategoryName(string? value) => !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= 80 ? value.Trim() : throw new ArgumentException("Category name must contain 1–80 characters.");

    private static async Task<IResult> LatestAsync(AppDbContext db, HttpContext context, CancellationToken ct, int page = 1, int pageSize = 20,
        int? categoryId = null, int? sourceId = null, string? language = null, string? search = null, DateTimeOffset? from = null, DateTimeOffset? to = null, bool saved = false)
    {
        page = Math.Clamp(page, 1, 100000); pageSize = Math.Clamp(pageSize, 1, 50);
        var query = PublicItems(db);
        if (categoryId.HasValue) query = query.Where(p => p.Channel.CategoryId == categoryId);
        if (sourceId.HasValue) query = query.Where(p => p.TelegramChannelId == sourceId);
        if (!string.IsNullOrWhiteSpace(language)) query = query.Where(p => p.Channel.Language == language);
        if (!string.IsNullOrWhiteSpace(search)) { var term = search.Trim()[..Math.Min(search.Trim().Length, 100)]; query = query.Where(p => p.Post.SinhalaSummary.Contains(term) || p.Channel.DisplayName.Contains(term)); }
        if (from.HasValue) { var start = from.Value.UtcDateTime; query = query.Where(p => p.Post.CreatedAt >= start); }
        if (to.HasValue) { var end = to.Value.UtcDateTime; query = query.Where(p => p.Post.CreatedAt <= end); }
        if (saved)
        {
            if (!int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || !await db.Users.AnyAsync(u => u.Id == userId && u.IsActive, ct)) return Results.Unauthorized();
            query = query.Where(p => db.PostBookmarks.Any(b => b.PostId == p.PostId && b.UserId == userId));
        }
        var total = await query.CountAsync(ct);
        var items = await IncludeItems(query).OrderByDescending(p => p.Post.CreatedAt).ThenByDescending(p => p.PostId).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return Results.Ok(new { items = await ProjectAsync(items, db, context, ct), page, pageSize, total, hasMore = page * pageSize < total });
    }

    private static IQueryable<TelegramPost> IncludeItems(IQueryable<TelegramPost> query) => query.Include(p => p.Post).Include(p => p.Channel).ThenInclude(c => c.Category).Include(p => p.Media);

    private static async Task<List<object>> ProjectAsync(List<TelegramPost> items, AppDbContext db, HttpContext context, CancellationToken ct)
    {
        var ids = items.Select(p => p.PostId).ToArray();
        var userId = int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var parsed) ? parsed : 0;
        var likes = await db.PostLikes.AsNoTracking().Where(l => ids.Contains(l.PostId)).ToListAsync(ct);
        var bookmarks = await db.PostBookmarks.AsNoTracking().Where(b => ids.Contains(b.PostId) && b.UserId == userId).Select(b => b.PostId).ToListAsync(ct);
        var comments = await db.Comments.AsNoTracking().Where(c => ids.Contains(c.PostId)).OrderBy(c => c.CreatedAt)
            .Select(c => new { c.Id, c.PostId, c.Content, c.CreatedAt, user = new { c.User.Id, c.User.DisplayName, c.User.Username, c.User.ProfileImageUrl } }).ToListAsync(ct);
        return items.Select(p => (object)new
        {
            id = p.PostId, feedType = "Latest", caption = p.Post.SinhalaSummary, sinhalaTitle = p.Channel.DisplayName, sinhalaSummary = p.Post.SinhalaSummary,
            source = p.Channel.DisplayName, sourceId = p.TelegramChannelId, profileImageUrl = p.Channel.ProfileImagePath == null ? null : "/api/news/media/" + p.Channel.ProfileImagePath,
            link = $"https://t.me/{p.Channel.Username}/{p.TelegramMessageId}", publishedAt = AsUtc(p.Post.CreatedAt), createdAt = AsUtc(p.Post.CreatedAt), p.EditedAtUtc,
            p.Post.Status, p.IsDeleted, p.IsSuppressed, p.Channel.Language, category = new { p.Channel.Category.Id, p.Channel.Category.Name },
            media = p.Media.OrderBy(m => m.SortOrder).Select(m => new { url = "/api/news/media/" + m.FilePath, thumbnailUrl = "/api/news/media/" + m.ThumbnailPath, m.Width, m.Height,
                m.Caption, entities = JsonSerializer.Deserialize<List<TelegramCaptionEntity>>(m.EntitiesJson), m.MimeType }).ToList(),
            likeCount = likes.Count(l => l.PostId == p.PostId), likedByCurrentUser = likes.Any(l => l.PostId == p.PostId && l.UserId == userId),
            bookmarkedByCurrentUser = bookmarks.Contains(p.PostId), comments = comments.Where(c => c.PostId == p.PostId).ToList()
        }).ToList();
    }

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    public static void Suppress(TelegramPost post, AppDbContext db)
    {
        post.IsSuppressed = true; post.Post.Status = "Hidden";
        post.Post.ImageUrl = null; post.Post.SinhalaSummary = ""; post.Post.SinhalaContent = null;
        db.TelegramPostMedia.RemoveRange(post.Media);
    }

    private static void Validate(TelegramChannelRequest request, TelegramOptions defaults)
    {
        if (request.Language is not ("Sinhala" or "English" or "Tamil" or "Other")) throw new ArgumentException("Choose Sinhala, English, Tamil or Other.");
        if (request.RedistributionPermissionStatus is not ("Authorized" or "Unconfirmed" or "Denied")) throw new ArgumentException("Invalid redistribution permission status.");
        if (request.RedistributionPermissionStatus == "Authorized" && string.IsNullOrWhiteSpace(request.PermissionNotes)) throw new ArgumentException("Record evidence of redistribution permission before authorizing this source.");
        if (request.PermissionNotes?.Length > 1000) throw new ArgumentException("Permission notes may contain at most 1000 characters.");
        if (request.IsAutoPublishEnabled && request.RedistributionPermissionStatus != "Authorized") throw new ArgumentException("Automatic publishing requires confirmed redistribution permission.");
        if ((request.SyncIntervalSeconds ?? defaults.DefaultSyncIntervalSeconds) is < 30 or > 86400 || (request.InitialFetchLimit ?? defaults.InitialFetchLimit) is < 1 or > 100 ||
            (request.MaxPostsPerSync ?? defaults.MaxPostsPerSync) is < 1 or > 500 || (request.RetentionDays ?? defaults.RetentionDays) is < 1 or > 365 || request.DisplayPriority is < 0 or > 1000)
            throw new ArgumentException("Settings out of range: polling 30–86400 seconds, initial import 1–100, batch 1–500, retention 1–365 days, priority 0–1000.");
    }

    private static void Apply(TelegramChannel channel, TelegramChannelRequest request, TelegramOptions defaults, HttpContext context)
    {
        if (channel.RedistributionPermissionStatus != request.RedistributionPermissionStatus || channel.PermissionNotes != request.PermissionNotes)
        {
            channel.PermissionRecordedAtUtc = DateTime.UtcNow;
            channel.PermissionRecordedByUserId = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        }
        channel.CategoryId = request.CategoryId; channel.Language = request.Language; channel.IsActive = request.IsActive;
        channel.IsAutoPublishEnabled = request.IsAutoPublishEnabled; channel.RedistributionPermissionStatus = request.RedistributionPermissionStatus;
        channel.PermissionNotes = request.PermissionNotes; channel.SyncIntervalSeconds = request.SyncIntervalSeconds ?? defaults.DefaultSyncIntervalSeconds;
        channel.InitialFetchLimit = request.InitialFetchLimit ?? defaults.InitialFetchLimit; channel.MaxPostsPerSync = request.MaxPostsPerSync ?? defaults.MaxPostsPerSync;
        channel.RetentionDays = request.RetentionDays ?? defaults.RetentionDays; channel.DisplayPriority = request.DisplayPriority;
        channel.UpdatedAtUtc = DateTime.UtcNow; channel.Version = Guid.NewGuid();
    }

    private static async Task<IResult> StatusAsync(AppDbContext db, ITelegramGateway gateway, ITelegramMediaStorage storage, IOptions<TelegramOptions> settings, CancellationToken ct)
    {
        var state = await db.TelegramSyncStates.AsNoTracking().SingleAsync(ct);
        var options = settings.Value;
        return Results.Ok(new
        {
            connection = gateway.Status, state.IsPaused, state.FloodWaitUntilUtc,
            totalChannels = await db.TelegramChannels.CountAsync(ct), activeChannels = await db.TelegramChannels.CountAsync(c => c.IsActive, ct),
            importedNews = await db.TelegramPosts.CountAsync(ct), publishedNews = await PublicItems(db).CountAsync(ct),
            pendingModeration = await db.TelegramPosts.CountAsync(p => p.Post.Status == "Pending" && !p.IsSuppressed && !p.IsDeleted, ct),
            importedToday = await db.TelegramPosts.CountAsync(p => p.ImportedAtUtc >= DateTime.UtcNow.Date, ct),
            failedAttempts = await db.TelegramSyncHistory.CountAsync(h => h.CompletedAtUtc != null && !h.Success, ct),
            lastSuccessfulSyncAtUtc = await db.TelegramChannels.MaxAsync(c => c.LastSuccessfulSyncAtUtc, ct),
            nextSyncAtUtc = await db.TelegramChannels.Where(c => c.IsActive && c.RedistributionPermissionStatus == "Authorized").MinAsync(c => c.NextSyncAtUtc, ct),
            mediaStorageBytes = storage.GetUsageBytes(),
            defaults = new { options.DefaultSyncIntervalSeconds, options.InitialFetchLimit, options.MaxPostsPerSync, options.RetentionDays, options.EnableAutomaticPublishing },
            authenticationInstructions = "Stop the application, run dotnet cd-newsfeed.dll --telegram-auth in an interactive server terminal as the service user, then restart. OTP and two-step passwords are never submitted through the website."
        });
    }
}
