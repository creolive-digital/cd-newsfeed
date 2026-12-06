using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using cd_newsfeed.Data;
using cd_newsfeed.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace NewsFeed.Tests;

public class TelegramIntegrationTests
{
    private static async Task<HttpClient> AdminAsync(TelegramApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/admin/auth/login", new { username = "qa-admin", password = "TestOnly-Admin-Password-2026!" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); client.DefaultRequestHeaders.Add("X-Telegram-Admin", "1"); return client;
    }
    private static async Task<HttpClient> MemberAsync(TelegramApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/register", new { username = "member" + Guid.NewGuid().ToString("N"), displayName = "Test Reader", password = "StrongTestPassword123!" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode); return client;
    }
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) { response.EnsureSuccessStatusCode(); return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone(); }

    [Fact]
    public async Task Public_feed_separates_tech_and_filters_paginates_unicode_items()
    {
        using var factory = new TelegramApplicationFactory(); using var visitor = factory.CreateClient();
        var id = await factory.AddChannelAsync();
        for (var i = 1; i <= 5; i++) factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(i, "සිංහල தமிழ் item " + i) with { PublishedAtUtc = DateTime.UtcNow.AddHours(-i) });
        await factory.SyncAsync(id);
        var response = await JsonAsync(await visitor.GetAsync($"/api/news/latest?sourceId={id}&language=Sinhala&search=தமிழ்&page=1&pageSize=2"));
        Assert.Equal(5, response.GetProperty("total").GetInt32()); Assert.True(response.GetProperty("hasMore").GetBoolean()); Assert.Equal(2, response.GetProperty("items").GetArrayLength());
        var first = response.GetProperty("items")[0]; Assert.Equal("Latest", first.GetProperty("feedType").GetString());
        Assert.EndsWith("Z", first.GetProperty("publishedAt").GetString()); Assert.Contains("සිංහල", first.GetProperty("caption").GetString());
        var firstId = first.GetProperty("id").GetInt32();
        var secondPage = await JsonAsync(await visitor.GetAsync("/api/news/latest?page=2&pageSize=2"));
        Assert.DoesNotContain(secondPage.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetInt32() == firstId);
        var mismatch = await JsonAsync(await visitor.GetAsync("/api/news/latest?language=Tamil")); Assert.Equal(0, mismatch.GetProperty("total").GetInt32());
        var dated = await JsonAsync(await visitor.GetAsync("/api/news/latest?from=" + Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O")))); Assert.Equal(0, dated.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync("/api/news/latest/" + firstId)).StatusCode);
        using var member = await MemberAsync(factory);
        var tech = await JsonAsync(await member.GetAsync("/api/feed")); Assert.Empty(tech.GetProperty("items").EnumerateArray());
        var raw = response.ToString(); Assert.DoesNotContain("FilePath", raw); Assert.DoesNotContain("ApiHash", raw); Assert.DoesNotContain(factory.StoragePath, raw);
    }

    [Fact]
    public async Task Telegram_sync_preserves_rss_content_and_original_tech_feed_behavior()
    {
        using var factory = new TelegramApplicationFactory(); using var member = await MemberAsync(factory);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Posts.Add(new Post { SinhalaTitle = "RSS tech article", SinhalaSummary = "Original RSS summary", Source = "RSS Publisher", IsAutoNews = true, Status = "Approved", ImageUrl = "/uploads/articles/publishers/original.jpg" });
            await db.SaveChangesAsync();
        }
        var id = await factory.AddChannelAsync(); factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1)); await factory.SyncAsync(id);
        var response = await JsonAsync(await member.GetAsync("/api/feed")); var items = response.GetProperty("items"); Assert.Equal(1, items.GetArrayLength());
        Assert.Equal("Original RSS summary", items[0].GetProperty("sinhalaSummary").GetString());
        Assert.Equal("/uploads/articles/publishers/original.jpg", items[0].GetProperty("imageUrl").GetString());
    }

    [Fact]
    public async Task Admin_mutations_require_role_active_account_and_csrf_header()
    {
        using var factory = new TelegramApplicationFactory(); using var visitor = factory.CreateClient(); using var member = await MemberAsync(factory);
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.GetAsync("/api/admin/telegram/channels")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync("/api/admin/telegram/status")).StatusCode);
        using var admin = await AdminAsync(factory);
        admin.DefaultRequestHeaders.Remove("X-Telegram-Admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PutAsJsonAsync("/api/admin/telegram/pause", new { isPaused = true })).StatusCode);
        admin.DefaultRequestHeaders.Add("X-Telegram-Admin", "1"); admin.DefaultRequestHeaders.Add("Origin", "https://evil.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PutAsJsonAsync("/api/admin/telegram/pause", new { isPaused = true })).StatusCode);
        admin.DefaultRequestHeaders.Remove("Origin");
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/admin/telegram/pause", new { isPaused = true })).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); db.Users.Single(u => u.Role == "Admin").IsActive = false; await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/admin/telegram/status")).StatusCode);
    }

    [Fact]
    public async Task Registration_normalizes_rejects_duplicates_and_requires_permission_evidence()
    {
        using var factory = new TelegramApplicationFactory(); using var admin = await AdminAsync(factory);
        using var scope = factory.Services.CreateScope(); var categoryId = scope.ServiceProvider.GetRequiredService<AppDbContext>().NewsCategories.First().Id;
        object Request(string channel, string permission = "Unconfirmed", string? notes = null) => new { channel, categoryId, redistributionPermissionStatus = permission, permissionNotes = notes };
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/admin/telegram/channels", Request("https://t.me/s/News1001"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/admin/telegram/channels", Request("@NEWS1001"))).StatusCode);
        factory.Gateway.ForceSameIdentity = true;
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/admin/telegram/channels", Request("alias1001"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/telegram/channels", Request("https://evil.example/ssrf"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/telegram/channels", Request("news1002", "Authorized"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/telegram/channels", new { channel = "news1002", categoryId, syncIntervalSeconds = 1 })).StatusCode);
        var list = await JsonAsync(await admin.GetAsync("/api/admin/telegram/channels")); Assert.Single(list.EnumerateArray()); Assert.Equal("news1001", list[0].GetProperty("username").GetString());
    }

    [Fact]
    public async Task Pending_content_and_media_are_private_and_legacy_approval_cannot_bypass_permission()
    {
        using var factory = new TelegramApplicationFactory(); using var visitor = factory.CreateClient(); var id = await factory.AddChannelAsync(automatic: false);
        factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1)); await factory.SyncAsync(id);
        int postId; string mediaUrl;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); postId = db.Posts.Single().Id; mediaUrl = "/api/news/media/" + db.TelegramPostMedia.Single().FilePath;
        }
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/api/news/latest/" + postId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(mediaUrl)).StatusCode);
        using var admin = await AdminAsync(factory);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(mediaUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PatchAsync($"/api/admin/posts/{postId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/admin/telegram/posts/{postId}/visibility", new { visible = true })).StatusCode);
        var media = await visitor.GetAsync(mediaUrl); Assert.Equal(HttpStatusCode.OK, media.StatusCode); Assert.Equal("image/webp", media.Content.Headers.ContentType?.MediaType); Assert.Equal("no-store", media.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync("/api/news/latest/" + postId)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/api/admin/telegram/posts/{postId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(mediaUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PatchAsJsonAsync($"/api/admin/telegram/posts/{postId}/visibility", new { visible = true })).StatusCode);
    }

    [Fact]
    public async Task Permission_revocation_hides_feed_media_and_social_actions_immediately()
    {
        using var factory = new TelegramApplicationFactory(); using var visitor = factory.CreateClient(); var id = await factory.AddChannelAsync();
        factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1)); await factory.SyncAsync(id);
        using var admin = await AdminAsync(factory); using var member = await MemberAsync(factory);
        var item = (await JsonAsync(await visitor.GetAsync("/api/news/latest"))).GetProperty("items")[0]; var postId = item.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await member.PostAsync($"/api/posts/{postId}/like", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.PostAsync($"/api/posts/{postId}/bookmark", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await member.PostAsJsonAsync($"/api/posts/{postId}/comments", new { content = "தமிழ் comment" })).StatusCode);
        var saved = await JsonAsync(await member.GetAsync("/api/news/latest?saved=true")); Assert.Equal(1, saved.GetProperty("total").GetInt32());
        int categoryId;
        using (var scope = factory.Services.CreateScope()) categoryId = scope.ServiceProvider.GetRequiredService<AppDbContext>().TelegramChannels.Single().CategoryId;
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/telegram/channels/{id}", new { channel = "news1001", categoryId, redistributionPermissionStatus = "Denied" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(item.GetProperty("media")[0].GetProperty("url").GetString())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.PostAsync($"/api/posts/{postId}/like", null)).StatusCode);
        Assert.Equal(0, (await JsonAsync(await visitor.GetAsync("/api/news/latest"))).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Category_controls_and_status_never_expose_secrets()
    {
        using var factory = new TelegramApplicationFactory(); using var admin = await AdminAsync(factory);
        var created = await JsonAsync(await admin.PostAsJsonAsync("/api/admin/telegram/categories", new { name = "Regional News" })); var id = created.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/telegram/categories/{id}", new { name = "District News" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/telegram/categories/{id}")).StatusCode);
        await factory.AddChannelAsync();
        var status = await JsonAsync(await admin.GetAsync("/api/admin/telegram/status")); var raw = status.ToString().ToLowerInvariant();
        Assert.DoesNotContain("apihash", raw); Assert.DoesNotContain("phonenumber", raw); Assert.DoesNotContain("sessionpath", raw); Assert.DoesNotContain(factory.StoragePath.ToLowerInvariant(), raw);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync("/api/admin/telegram/sync", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/admin/telegram/reconnect", null)).StatusCode);
    }
}
