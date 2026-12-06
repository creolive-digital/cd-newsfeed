using cd_newsfeed.Data;
using cd_newsfeed.Models;
using cd_newsfeed.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace NewsFeed.Tests;

public class TelegramSyncTests
{
    [Theory]
    [InlineData("@Channel_Name", "channel_name")]
    [InlineData("channelname", "channelname")]
    [InlineData("https://t.me/channelname", "channelname")]
    [InlineData("https://t.me/s/ChannelName/", "channelname")]
    [InlineData("  @news123  ", "news123")]
    public void Normalizes_supported_channel_inputs(string input, string expected) => Assert.Equal(expected, TelegramChannelInput.Normalize(input));

    [Theory]
    [InlineData("https://evil.example/channel")]
    [InlineData("https://t.me.evil.example/channel")]
    [InlineData("https://t.me/+private")]
    [InlineData("https://t.me/channel/123")]
    [InlineData("https://t.me/s/channel/123")]
    [InlineData("https://t.me/channel?foo=1")]
    [InlineData("https://t.me/channel#fragment")]
    [InlineData("https://user@t.me/channel")]
    [InlineData("http://t.me/channel")]
    [InlineData("file:///etc/passwd")]
    [InlineData("@abc")]
    [InlineData("@@channel")]
    [InlineData("https://t.me/%63hannel")]
    public void Rejects_private_or_unsafe_channel_inputs(string input) => Assert.Throws<ArgumentException>(() => TelegramChannelInput.Normalize(input));

    [Fact]
    public async Task Imports_unicode_caption_and_album_once_and_commits_checkpoint()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient();
        var id = await factory.AddChannelAsync();
        var first = FakeTelegramGateway.Photo(10, album: 777);
        factory.Gateway.Messages.AddRange([first, FakeTelegramGateway.Photo(11, "", 777)]);
        Assert.Equal(1, await factory.SyncAsync(id));
        Assert.Equal(0, await factory.SyncAsync(id));
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var item = await db.TelegramPosts.Include(p => p.Post).Include(p => p.Media).SingleAsync();
        Assert.Equal(first.Caption, item.Post.SinhalaSummary);
        Assert.Equal(2, item.Media.Count); Assert.Equal("Approved", item.Post.Status); Assert.Equal("Latest", item.Post.FeedType);
        Assert.Equal("https://t.me/news1001/10", item.Post.Link);
        Assert.Equal(11, (await db.TelegramChannels.SingleAsync()).LastMessageId);
        Assert.Equal(2, factory.Gateway.Downloads);
        Assert.Single(db.Posts); Assert.All(await db.TelegramSyncHistory.ToListAsync(), history => Assert.True(history.Success));
    }

    [Fact]
    public void Grouping_rejects_mixed_unsupported_and_protected_albums()
    {
        var photo = FakeTelegramGateway.Photo(1, album: 2);
        var video = FakeTelegramGateway.Photo(2, "", 2) with { Photo = null, PhotoId = null };
        var text = FakeTelegramGateway.Photo(3) with { Photo = null, PhotoId = null };
        Assert.Empty(TelegramNewsUpdaterService.GroupEligible([photo,video,text,FakeTelegramGateway.Photo(4) with { IsProtected = true }]));
    }

    [Theory]
    [InlineData("Unconfirmed")]
    [InlineData("Denied")]
    public async Task Does_not_read_or_download_unlicensed_sources(string permission)
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient();
        var id = await factory.AddChannelAsync(permission); factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1));
        Assert.Equal(0, await factory.SyncAsync(id)); Assert.Equal(0, factory.Gateway.Resolutions); Assert.Equal(0, factory.Gateway.Downloads);
    }

    [Fact]
    public async Task Edits_preserve_caption_and_deletions_hide_existing_post()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient();
        var id = await factory.AddChannelAsync(automatic: false); factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(10));
        await factory.SyncAsync(id);
        factory.Gateway.Messages[0] = factory.Gateway.Messages[0] with { Caption = "සංස්කරණය\nதிருத்தம் <script>alert(1)</script>", EditedAtUtc = DateTime.UtcNow };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); var item = db.Posts.Single(); item.Status = "Approved"; await db.SaveChangesAsync();
        }
        await factory.SyncAsync(id); // Cursor rotates after first pass.
        await factory.SyncAsync(id);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); var item = await db.TelegramPosts.Include(p => p.Post).SingleAsync();
            Assert.Equal(factory.Gateway.Messages[0].Caption, item.Post.SinhalaSummary); Assert.NotNull(item.EditedAtUtc); Assert.Equal("Pending", item.Post.Status);
        }
        factory.Gateway.Messages.Clear(); await factory.SyncAsync(id); await factory.SyncAsync(id);
        using var checkScope = factory.Services.CreateScope(); var check = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(check.TelegramPosts.Single().IsDeleted); Assert.Equal("Hidden", check.Posts.Single().Status); Assert.Empty(check.TelegramPostMedia);
    }

    [Fact]
    public async Task Album_partial_deletion_reconciles_surviving_images()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient();
        var id = await factory.AddChannelAsync(); factory.Gateway.Messages.AddRange([FakeTelegramGateway.Photo(10, album: 5), FakeTelegramGateway.Photo(11, "", 5)]);
        await factory.SyncAsync(id); factory.Gateway.Messages.RemoveAt(1); await factory.SyncAsync(id); await factory.SyncAsync(id);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Single(db.TelegramPostMedia); Assert.Single(db.TelegramPosts); Assert.False(db.TelegramPosts.Single().IsDeleted);
    }

    [Fact]
    public async Task Rate_limit_sets_persistent_account_cooldown_and_preserves_checkpoint()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient();
        var id = await factory.AddChannelAsync(); factory.Gateway.Failure = new TelegramFloodWaitException(120);
        await factory.SyncAsync(id);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(db.TelegramSyncStates.Single().FloodWaitUntilUtc > DateTime.UtcNow.AddSeconds(100));
        Assert.Equal(0, db.TelegramChannels.Single().LastMessageId); Assert.False(db.TelegramSyncHistory.Single().Success);
        await factory.SyncAsync(id); Assert.Equal(1, factory.Gateway.Resolutions);
    }

    [Fact]
    public async Task Failed_channel_does_not_block_a_different_channel_or_rss_feed()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient();
        var first = await factory.AddChannelAsync(); var second = await factory.AddChannelAsync(remoteId: 1002);
        factory.Gateway.Failure = new IOException("sensitive upstream text"); await factory.SyncAsync(first);
        factory.Gateway.Failure = null; factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1)); Assert.Equal(1, await factory.SyncAsync(second));
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.DoesNotContain("sensitive", db.TelegramSyncHistory.First(h => !h.Success).Error);
        Assert.True(db.NewsFetcherStates.Single().IsEnabled);
    }

    [Fact]
    public async Task Failed_media_import_has_no_partial_album_or_advanced_checkpoint()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient(); var id = await factory.AddChannelAsync();
        factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1)); factory.Gateway.BrokenImage = true;
        await factory.SyncAsync(id);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); Assert.Empty(db.TelegramPosts); Assert.Equal(0, db.TelegramChannels.Single().LastMessageId);
        }
        factory.Gateway.BrokenImage = false; Assert.Equal(1, await factory.SyncAsync(id));
    }

    [Fact]
    public async Task Catchup_continues_across_bounded_runs_without_skipping_messages()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient(); var id = await factory.AddChannelAsync();
        factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1)); await factory.SyncAsync(id);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); var channel = db.TelegramChannels.Single(); channel.MaxPostsPerSync = 2; await db.SaveChangesAsync();
        }
        factory.Gateway.PageSize = 3;
        factory.Gateway.Messages.AddRange(Enumerable.Range(2, 7).Select(i => FakeTelegramGateway.Photo(i)));
        for (var run = 0; run < 5; run++) await factory.SyncAsync(id);
        using var checkScope = factory.Services.CreateScope(); var check = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(8, check.TelegramPosts.Count()); Assert.Equal(8, check.TelegramChannels.Single().LastMessageId); Assert.Null(check.TelegramChannels.Single().BackfillOffsetId);
    }

    [Fact]
    public async Task Concurrent_syncs_are_serialized_and_takedowns_survive_resync()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient(); var id = await factory.AddChannelAsync();
        factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1)); await Task.WhenAll(factory.SyncAsync(id), factory.SyncAsync(id));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); Assert.Single(db.TelegramPosts);
            db.Posts.Remove(db.Posts.Single()); await db.SaveChangesAsync();
        }
        factory.Gateway.Messages[0] = factory.Gateway.Messages[0] with { Caption = "Updated after takedown" };
        await factory.SyncAsync(id); await factory.SyncAsync(id);
        using var checkScope = factory.Services.CreateScope(); var check = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(check.TelegramPosts.Single().IsSuppressed); Assert.Equal("Hidden", check.Posts.Single().Status);
    }

    [Fact]
    public async Task Retention_archives_content_and_media_cleanup_preserves_referenced_files()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient(); var id = await factory.AddChannelAsync();
        factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1)); await factory.SyncAsync(id);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); db.Posts.Single().CreatedAt = DateTime.UtcNow.AddDays(-31); await db.SaveChangesAsync();
        }
        await factory.Services.GetRequiredService<TelegramNewsUpdaterService>().CleanupAsync(default);
        using var checkScope = factory.Services.CreateScope(); var check = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("Archived", check.Posts.Single().Status); Assert.Empty(check.TelegramPostMedia);
        var orphan = Path.Combine(factory.StoragePath, new string('a',64) + ".png"); await File.WriteAllBytesAsync(orphan, [1]); File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-2));
        Assert.True(await factory.Services.GetRequiredService<TelegramNewsUpdaterService>().CleanupAsync(default) > 0); Assert.False(File.Exists(orphan));
    }

    [Fact]
    public async Task Storage_rejects_malformed_oversized_and_traversal_inputs_and_deduplicates()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient();
        var storage = factory.Services.GetRequiredService<ITelegramMediaStorage>();
        Assert.Null(storage.GetPath("../../session.dat")); Assert.Null(storage.GetPath("unsafe.svg"));
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.StoreAsync((stream, ct) => stream.WriteAsync("<html>fake</html>"u8.ToArray(), ct).AsTask(), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.StoreAsync((stream, ct) => stream.WriteAsync(new byte[1048577], ct).AsTask(), default));
        var photo = FakeTelegramGateway.PhotoBytes();
        var first = await storage.StoreAsync((stream, ct) => stream.WriteAsync(photo, ct).AsTask(), default);
        var second = await storage.StoreAsync((stream, ct) => stream.WriteAsync(photo, ct).AsTask(), default);
        Assert.Equal(first.FileName, second.FileName); Assert.Equal(64, first.Width); Assert.Equal(32, first.Height);
        Assert.Equal(2, Directory.GetFiles(factory.StoragePath).Length); Assert.True(File.Exists(storage.GetPath(first.ThumbnailName)));
    }

    [Fact]
    public async Task Initial_import_limits_to_latest_twenty_and_album_across_pages_stays_one_item()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient(); var id = await factory.AddChannelAsync();
        factory.Gateway.Messages.AddRange(Enumerable.Range(1,30).Select(i => FakeTelegramGateway.Photo(i)));
        Assert.Equal(20, await factory.SyncAsync(id));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); Assert.Equal(30, db.TelegramChannels.Single().LastMessageId); Assert.Equal(11, db.TelegramPosts.Min(p => p.TelegramMessageId));
        }
        factory.Gateway.PageSize = 1;
        factory.Gateway.Messages.AddRange([FakeTelegramGateway.Photo(31, album: 99), FakeTelegramGateway.Photo(32, "", 99)]);
        Assert.Equal(1, await factory.SyncAsync(id));
        using var checkScope = factory.Services.CreateScope(); var check = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var album = await check.TelegramPosts.Include(p => p.Media).SingleAsync(p => p.GroupedMediaId == 99);
        Assert.Equal(2, album.Media.Count);
    }

    [Fact]
    public async Task Protected_channel_hides_previous_imports_and_shared_captions_do_not_merge_sources()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient();
        var first = await factory.AddChannelAsync(); var second = await factory.AddChannelAsync(remoteId: 1002);
        factory.Gateway.Messages.Add(FakeTelegramGateway.Photo(1));
        await factory.SyncAsync(first); await factory.SyncAsync(second);
        Assert.Equal(1, factory.Gateway.Downloads); // Reused the same Telegram photo identifier.
        factory.Gateway.Protected = true; await factory.SyncAsync(first);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, db.TelegramPosts.Count());
        Assert.Equal("Hidden", db.TelegramPosts.Include(p => p.Post).Single(p => p.TelegramChannelId == first).Post.Status);
        Assert.Equal("Approved", db.TelegramPosts.Include(p => p.Post).Single(p => p.TelegramChannelId == second).Post.Status);
    }

    [Fact]
    public async Task Missing_session_requires_manual_authentication_without_network_access()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient();
        var environment = factory.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostEnvironment>();
        var options = new TelegramOptions { ApiId = 1, ApiHash = "placeholder-not-a-real-api-hash", PhoneNumber = "+10000000000", SessionPath = Path.Combine(factory.StoragePath, "missing-session.dat") };
        Assert.Throws<TelegramAuthenticationRequiredException>(() => new TelegramSession(options, environment, interactive: false));
        Assert.False(File.Exists(options.SessionPath));
        using var limit = new LimitedImageStream(10, default);
        Assert.Throws<InvalidDataException>(() => limit.SetLength(11));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await limit.WriteAsync(new byte[11]));
    }

    [Fact]
    public async Task Disabled_integration_and_cancellation_do_not_access_telegram()
    {
        using var factory = new TelegramApplicationFactory(); using var client = factory.CreateClient(); var id = await factory.AddChannelAsync();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => factory.SyncAsync(id, cancelled.Token));
        var service = factory.Services.GetRequiredService<TelegramNewsUpdaterService>();
        await service.StartAsync(default); await service.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        Assert.True(service.ExecuteTask?.IsCompleted);
        using var baseline = new NewsFeedApplicationFactory(); using var baselineClient = baseline.CreateClient();
        var gateway = baseline.Services.GetRequiredService<ITelegramGateway>();
        Assert.False(gateway.Status.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.ResolveAsync("newschannel", default));
    }
}
