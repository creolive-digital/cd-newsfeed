using cd_newsfeed.Data;
using cd_newsfeed.Models;
using cd_newsfeed.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;

namespace NewsFeed.Tests;

public sealed class TelegramApplicationFactory : NewsFeedApplicationFactory
{
    public FakeTelegramGateway Gateway { get; } = new();
    public string StoragePath { get; } = Path.Combine(Path.GetTempPath(), "cd-telegram-tests", Guid.NewGuid().ToString("N"));
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ITelegramGateway>(); services.AddSingleton<ITelegramGateway>(Gateway);
            services.Configure<TelegramOptions>(options => { options.Enabled = true; options.MediaStoragePath = StoragePath; options.MaxImageSizeMB = 1; options.EnableAutomaticPublishing = true; });
        });
    }

    public async Task<int> AddChannelAsync(string permission = "Authorized", long remoteId = 1001, bool automatic = true)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var category = db.NewsCategories.First();
        var source = new TelegramChannel { TelegramChannelId = remoteId, Username = "news" + remoteId, DisplayName = "News " + remoteId,
            CategoryId = category.Id, Language = "Sinhala", RedistributionPermissionStatus = permission, IsAutoPublishEnabled = automatic, PermissionNotes = "Publisher license on file" };
        db.TelegramChannels.Add(source); await db.SaveChangesAsync(); return source.Id;
    }

    public Task<int> SyncAsync(int id, CancellationToken ct = default) => Services.GetRequiredService<TelegramNewsUpdaterService>().SyncChannelAsync(id, ct);
}

public sealed class FakeTelegramGateway : ITelegramGateway
{
    public List<TelegramRemoteMessage> Messages { get; } = [];
    public List<(int Offset, int Min)> Reads { get; } = [];
    public int Downloads { get; private set; }
    public int Resolutions { get; private set; }
    public Exception? Failure { get; set; }
    public bool Protected { get; set; }
    public bool BrokenImage { get; set; }
    public bool ForceSameIdentity { get; set; }
    public int PageSize { get; set; } = 100;
    public TelegramConnectionStatus Status => new(true, Failure == null, Failure == null ? "Connected (fake)" : "Connection unavailable", null);
    public Task<TelegramRemoteChannel> ResolveAsync(string username, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Resolutions++;
        if (Failure != null) throw Failure;
        var digits = new string(username.Where(char.IsDigit).ToArray());
        var id = ForceSameIdentity || digits.Length == 0 ? 1001 : long.Parse(digits);
        return Task.FromResult(new TelegramRemoteChannel(id, username, "සත්‍ය News தமிழ்", "Public channel", Protected));
    }
    public Task<TelegramHistoryPage> ReadHistoryAsync(TelegramRemoteChannel channel, int offsetId, int minId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Reads.Add((offsetId,minId));
        var all = Messages.Where(m => m.Id > minId && (offsetId == 0 || m.Id < offsetId)).OrderByDescending(m => m.Id).ToArray();
        var page = all.Take(PageSize).ToArray();
        return Task.FromResult(new TelegramHistoryPage(page, page.Length == 0 ? 0 : page.Min(m => m.Id), page.Length == 0 ? 0 : page.Max(m => m.Id), all.Length > PageSize));
    }
    public Task<IReadOnlyList<TelegramRemoteMessage>> ReadMessagesAsync(TelegramRemoteChannel channel, int[] ids, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<TelegramRemoteMessage>>(Messages.Where(m => ids.Contains(m.Id)).ToArray());
    }
    public async Task DownloadPhotoAsync(object photo, Stream destination, CancellationToken ct)
    {
        Downloads++;
        await destination.WriteAsync(BrokenImage ? "<svg onload='evil()'/>"u8.ToArray() : PhotoBytes(), ct);
    }
    public Task DownloadProfilePhotoAsync(TelegramRemoteChannel channel, Stream destination, CancellationToken ct) => DownloadPhotoAsync("avatar", destination, ct);
    public Task ReconnectAsync(CancellationToken ct) { ct.ThrowIfCancellationRequested(); if (Failure != null) throw Failure; return Task.CompletedTask; }

    public static TelegramRemoteMessage Photo(int id, string caption = "සිංහල පුවත්\nதமிழ் செய்திகள் 📰\nhttps://example.org/news", long? album = null) =>
        new(id, album, caption, DateTime.UtcNow.AddMinutes(-5), null, false, "photo" + id, new object(), [new("bold", 0, Math.Min(6, caption.Length))]);

    public static byte[] PhotoBytes(int width = 64, int height = 32)
    {
        using var bitmap = new SKBitmap(width, height); bitmap.Erase(SKColors.Teal);
        using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
