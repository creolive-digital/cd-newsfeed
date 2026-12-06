using cd_newsfeed.Models;

namespace cd_newsfeed.Services;

public sealed record TelegramRemoteChannel(long Id, string Username, string Title, string? Description, bool IsProtected, object? Photo = null);
public sealed record TelegramRemoteMessage(int Id, long? GroupedId, string Caption, DateTime PublishedAtUtc,
    DateTime? EditedAtUtc, bool IsProtected, string? PhotoId, object? Photo,
    IReadOnlyList<TelegramCaptionEntity> Entities);
public sealed record TelegramHistoryPage(IReadOnlyList<TelegramRemoteMessage> Messages, int OldestId, int NewestId, bool HasMore);
public sealed record TelegramConnectionStatus(bool Enabled, bool Authenticated, string State, DateTime? LastConnectedAtUtc);
public sealed record TelegramUpdateHint(long ChannelId, int[] MessageIds);
public sealed class TelegramFloodWaitException(int seconds) : Exception("Telegram rate limit; synchronization is deferred.")
{
    public int Seconds { get; } = Math.Max(1, seconds);
}
public sealed class TelegramAuthenticationRequiredException() : Exception("Run the Telegram authentication utility on the server.");

public interface ITelegramGateway
{
    TelegramConnectionStatus Status { get; }
    IReadOnlyList<TelegramUpdateHint> DrainUpdateHints() => [];
    Task<TelegramRemoteChannel> ResolveAsync(string username, CancellationToken cancellationToken);
    Task<TelegramHistoryPage> ReadHistoryAsync(TelegramRemoteChannel channel, int offsetId, int minId, CancellationToken cancellationToken);
    Task<IReadOnlyList<TelegramRemoteMessage>> ReadMessagesAsync(TelegramRemoteChannel channel, int[] ids, CancellationToken cancellationToken);
    Task DownloadPhotoAsync(object photo, Stream destination, CancellationToken cancellationToken);
    Task DownloadProfilePhotoAsync(TelegramRemoteChannel channel, Stream destination, CancellationToken cancellationToken);
    Task ReconnectAsync(CancellationToken cancellationToken);
}
