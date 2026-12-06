using Microsoft.Extensions.Options;
using TL;
using WTelegram;
using cd_newsfeed.Models;

namespace cd_newsfeed.Services;

public sealed class WTelegramGateway(IOptions<TelegramOptions> settings, IHostEnvironment environment) : ITelegramGateway, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<long, Channel> _channels = [];
    private TelegramSession? _session;
    private DateTime _floodWaitUntilUtc;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, System.Collections.Concurrent.ConcurrentDictionary<int, byte>> _updates = new();
    private TelegramConnectionStatus _status = new(settings.Value.Enabled, false, settings.Value.Enabled ? "Authentication required" : "Disabled", null);
    public TelegramConnectionStatus Status => _session?.Client.Disconnected == true ? _status with { Authenticated = false, State = "Disconnected; reconnect pending" } : _status;

    private async Task<T> CallAsync<T>(Func<Client, Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!settings.Value.Enabled) throw new InvalidOperationException("Telegram integration is disabled.");
            if (_floodWaitUntilUtc > DateTime.UtcNow) throw new TelegramFloodWaitException((int)Math.Ceiling((_floodWaitUntilUtc - DateTime.UtcNow).TotalSeconds));
            if (_session == null)
            {
                _session = new TelegramSession(settings.Value, environment, interactive: false);
                _session.Client.OnUpdates += updates =>
                {
                    foreach (var update in updates.UpdateList)
                    {
                        if (update is UpdateNewMessage { message: Message { peer_id: PeerChannel peer } message }) AddHint(peer.channel_id, [message.id]);
                        else if (update is UpdateEditMessage { message: Message { peer_id: PeerChannel editPeer } edit }) AddHint(editPeer.channel_id, [edit.id]);
                        else if (update is UpdateDeleteChannelMessages deleted) AddHint(deleted.channel_id, deleted.messages);
                    }
                    return Task.CompletedTask;
                };
                await _session.Client.LoginUserIfNeeded(reloginOnFailedResume: false).WaitAsync(TimeSpan.FromSeconds(settings.Value.RequestTimeoutSeconds), ct);
                _status = new(true, true, "Connected", DateTime.UtcNow);
            }
            return await action(_session.Client).WaitAsync(TimeSpan.FromSeconds(settings.Value.RequestTimeoutSeconds), ct);
        }
        catch (RpcException ex) when (ex.Code == 420)
        {
            _floodWaitUntilUtc = DateTime.UtcNow.AddSeconds(ex.X > 0 ? ex.X : 60);
            throw new TelegramFloodWaitException(ex.X > 0 ? ex.X : 60);
        }
        catch (TelegramFloodWaitException) { throw; }
        catch (Exception ex)
        {
            _session?.Dispose();
            _session = null;
            _channels.Clear();
            _status = new(settings.Value.Enabled, false,
                ex is TelegramAuthenticationRequiredException || ex is RpcException { Code: 401 } ? "Authentication required" : "Connection unavailable", _status.LastConnectedAtUtc);
            throw;
        }
        finally { _gate.Release(); }
    }

    public Task<TelegramRemoteChannel> ResolveAsync(string username, CancellationToken cancellationToken) => CallAsync(async client =>
    {
        var resolved = await client.Contacts_ResolveUsername(TelegramChannelInput.Normalize(username));
        var channel = resolved.chats.Values.OfType<Channel>().FirstOrDefault(c => c.flags.HasFlag(Channel.Flags.broadcast) && c.username != null)
            ?? throw new ArgumentException("The username must resolve to an accessible public broadcast channel.");
        _channels[channel.id] = channel;
        var full = await client.Channels_GetFullChannel(channel);
        return new TelegramRemoteChannel(channel.id, channel.username.ToLowerInvariant(), channel.title,
            (full.full_chat as ChannelFull)?.about, channel.flags.HasFlag(Channel.Flags.noforwards), channel.photo is ChatPhoto ? channel.photo : null);
    }, cancellationToken);

    public Task<TelegramHistoryPage> ReadHistoryAsync(TelegramRemoteChannel channel, int offsetId, int minId, CancellationToken cancellationToken) => CallAsync(async client =>
    {
        var history = await client.Messages_GetHistory(_channels[channel.Id], offset_id: offsetId, limit: 100, min_id: minId);
        var all = history.Messages;
        return new TelegramHistoryPage(all.OfType<Message>().Select(Map).ToArray(), all.Length == 0 ? 0 : all.Min(m => m.ID),
            all.Length == 0 ? 0 : all.Max(m => m.ID), all.Length >= 100);
    }, cancellationToken);

    public Task<IReadOnlyList<TelegramRemoteMessage>> ReadMessagesAsync(TelegramRemoteChannel channel, int[] ids, CancellationToken cancellationToken) => CallAsync<IReadOnlyList<TelegramRemoteMessage>>(async client =>
    {
        var messages = await client.Channels_GetMessages(_channels[channel.Id], ids.Select(id => (InputMessage)new InputMessageID { id = id }).ToArray());
        return messages.Messages.OfType<Message>().Select(Map).ToArray();
    }, cancellationToken);

    public Task DownloadPhotoAsync(object photo, Stream destination, CancellationToken cancellationToken) => CallAsync(async client =>
    {
        await client.DownloadFileAsync((Photo)photo, destination);
        return true;
    }, cancellationToken);

    public Task DownloadProfilePhotoAsync(TelegramRemoteChannel channel, Stream destination, CancellationToken cancellationToken) => CallAsync(async client =>
    {
        await client.DownloadProfilePhotoAsync(_channels[channel.Id], destination);
        return true;
    }, cancellationToken);

    public async Task ReconnectAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { _session?.Dispose(); _session = null; _channels.Clear(); }
        finally { _gate.Release(); }
        await CallAsync(async client => { await client.LoginUserIfNeeded(reloginOnFailedResume: false); return true; }, cancellationToken);
    }

    private void AddHint(long channelId, int[] ids)
    {
        // Hints are an optimization. Bounded queues may drop excess hints; periodic reconciliation recovers them.
        if (_updates.Count >= 1000 && !_updates.ContainsKey(channelId)) return;
        var pending = _updates.GetOrAdd(channelId, _ => new());
        foreach (var id in ids) if (pending.Count < 1000) pending.TryAdd(id, 0);
    }

    public IReadOnlyList<TelegramUpdateHint> DrainUpdateHints()
    {
        var result = new List<TelegramUpdateHint>();
        foreach (var key in _updates.Keys)
            if (_updates.TryRemove(key, out var messages)) result.Add(new(key, messages.Keys.ToArray()));
        return result;
    }

    private static TelegramRemoteMessage Map(Message message)
    {
        var photo = (message.media as MessageMediaPhoto)?.photo as Photo;
        var entities = (message.entities ?? []).Select<MessageEntity, TelegramCaptionEntity?>(entity => entity switch
        {
            MessageEntityBold e => new("bold", e.offset, e.length),
            MessageEntityItalic e => new("italic", e.offset, e.length),
            MessageEntityUnderline e => new("underline", e.offset, e.length),
            MessageEntityStrike e => new("strike", e.offset, e.length),
            MessageEntityCode e => new("code", e.offset, e.length),
            MessageEntityTextUrl e => new("link", e.offset, e.length, SafeUrl(e.url)),
            MessageEntityUrl e => new("link", e.offset, e.length, e.offset >= 0 && e.length > 0 && e.offset + e.length <= message.message.Length ? SafeUrl(message.message.Substring(e.offset, e.length)) : null),
            _ => null
        }).OfType<TelegramCaptionEntity>().ToArray();
        return new(message.id, message.grouped_id == 0 ? null : message.grouped_id, message.message ?? "",
            DateTime.SpecifyKind(message.date, DateTimeKind.Utc), message.edit_date == default ? null : DateTime.SpecifyKind(message.edit_date, DateTimeKind.Utc),
            message.flags.HasFlag(Message.Flags.noforwards), photo?.id.ToString(), photo, entities);
    }

    private static string? SafeUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? uri.AbsoluteUri : null;
    public void Dispose() { _session?.Dispose(); _gate.Dispose(); }
}
