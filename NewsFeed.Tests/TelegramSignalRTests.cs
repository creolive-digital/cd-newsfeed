using cd_newsfeed.Data;
using cd_newsfeed.Models;
using cd_newsfeed.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;

namespace NewsFeed.Tests;

public class TelegramSignalRTests
{
    [Fact]
    public async Task Published_latest_changes_emit_separate_event_and_tech_event_is_preserved()
    {
        var hub = new RecordingHub();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, hub);
        db.Posts.Add(new Post { FeedType = "Latest", Status = "Approved", SinhalaTitle = "News" });
        await db.SaveChangesAsync();
        Assert.Contains(hub.Events, e => e == (FeedHub.LatestGroup, "LatestNewsChanged"));
        Assert.DoesNotContain(hub.Events, e => e.Event == "FeedChanged");
        hub.Events.Clear();
        db.Posts.Add(new Post { SinhalaTitle = "RSS tech", IsAutoNews = true, Status = "Approved" }); await db.SaveChangesAsync();
        Assert.Contains(hub.Events, e => e == (FeedHub.FeedGroup, "FeedChanged"));
        Assert.DoesNotContain(hub.Events, e => e.Event == "LatestNewsChanged");
        hub.Events.Clear();
        db.PostLikes.Add(new PostLike { PostId = db.Posts.Single(p => p.FeedType == "Latest").Id, UserId = 77 });
        await db.SaveChangesAsync();
        Assert.Contains(hub.Events, e => e == (FeedHub.LatestGroup, "LatestNewsChanged"));
        Assert.DoesNotContain(hub.Events, e => e.Event == "FeedChanged");
    }

    [Fact]
    public async Task Optional_latest_events_can_be_disabled_and_transport_failure_does_not_undo_commit()
    {
        var hub = new RecordingHub();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, hub,
            Options.Create(new TelegramOptions { EnableRealTimeUpdates = false }));
        db.Posts.Add(new Post { FeedType = "Latest", Status = "Pending", SinhalaTitle = "Not public" }); await db.SaveChangesAsync();
        Assert.DoesNotContain(hub.Events, e => e.Event == "LatestNewsChanged");
        hub.Fail = true; db.Posts.Add(new Post { Status = "Approved", SinhalaTitle = "RSS" }); await db.SaveChangesAsync();
        Assert.Equal(2, await db.Posts.CountAsync());
    }

    [Fact]
    public void Sql_server_model_enforces_unique_identity_and_generates_additive_migration_and_retention_query()
    {
        using var db = new AppDbContextFactory().CreateDbContext([]);
        var channel = db.Model.FindEntityType(typeof(TelegramChannel))!;
        Assert.Contains(channel.GetIndexes(), index => index.IsUnique && index.Properties.Select(p => p.Name).SequenceEqual(["TelegramChannelId"]));
        var media = db.Model.FindEntityType(typeof(TelegramPostMedia))!;
        Assert.Contains(media.GetIndexes(), index => index.IsUnique && index.Properties.Select(p => p.Name).SequenceEqual(["TelegramChannelId", "TelegramMessageId"]));
        var sql = TelegramNewsEndpoints.PublicItems(db).ToQueryString(); Assert.Contains("DATEADD", sql); Assert.Contains("Authorized", sql);
        var migration = db.GetService<IMigrator>().GenerateScript("20261114100200_InitialCreate", "20261206161249_AddTelegramNews");
        Assert.Contains("ALTER TABLE [Posts] ADD [FeedType]", migration); Assert.Contains("DEFAULT N'Tech'", migration); Assert.DoesNotContain("DROP TABLE", migration);
    }

    private sealed class RecordingHub : IHubContext<FeedHub>
    {
        public List<(string Group, string Event)> Events { get; } = [];
        public bool Fail { get; set; }
        public IHubClients Clients => new RecordingClients(this);
        public IGroupManager Groups => new GroupManager();
        private sealed class Proxy(RecordingHub hub, string group) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                Assert.Empty(args); hub.Events.Add((group, method));
                return hub.Fail ? Task.FromException(new IOException("offline")) : Task.CompletedTask;
            }
        }
        private sealed class RecordingClients(RecordingHub hub) : IHubClients
        {
            public IClientProxy All => new Proxy(hub, "all");
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => All;
            public IClientProxy Client(string connectionId) => new Proxy(hub, connectionId);
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => All;
            public IClientProxy Group(string groupName) => new Proxy(hub, groupName);
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Group(groupName);
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => All;
            public IClientProxy User(string userId) => Client(userId);
            public IClientProxy Users(IReadOnlyList<string> userIds) => All;
        }
        private sealed class GroupManager : IGroupManager
        {
            public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
