using System.Text.RegularExpressions;

namespace cd_newsfeed.Services;

public sealed class TelegramOptions
{
    public bool Enabled { get; set; }
    public int ApiId { get; set; }
    public string ApiHash { get; set; } = "";
    public string PhoneNumber { get; set; } = "";
    public string SessionPath { get; set; } = "App_Data/Telegram/session.dat";
    public string MediaStoragePath { get; set; } = "App_Data/TelegramMedia";
    public int DefaultSyncIntervalSeconds { get; set; } = 60;
    public int InitialFetchLimit { get; set; } = 20;
    public int MaxPostsPerSync { get; set; } = 100;
    public int MaxHistoryPagesPerSync { get; set; } = 10;
    public int RetentionDays { get; set; } = 30;
    public int MaxImageSizeMB { get; set; } = 10;
    public int MaxImagePixels { get; set; } = 40_000_000;
    public int ReconcileBatchSize { get; set; } = 100;
    public int RequestTimeoutSeconds { get; set; } = 90;
    public bool EnableImageOptimization { get; set; } = true;
    public bool EnableRealTimeUpdates { get; set; } = true;
    public bool EnableAutomaticPublishing { get; set; }
    public string[] Categories { get; set; } = ["Local News", "World News", "Breaking News", "Politics", "Business", "Sports", "Entertainment", "Weather", "Technology", "Other"];
}

public static partial class TelegramChannelInput
{
    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{3,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernamePattern();

    public static string Normalize(string? input)
    {
        var value = input?.Trim() ?? "";
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (value.Contains('%') || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host != "t.me" || !uri.IsDefaultPort ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException("Use a public t.me channel URL or @username.");
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            value = parts.Length == 1 ? parts[0] : parts.Length == 2 && parts[0] == "s" ? parts[1] : "";
        }
        else if (value.StartsWith('@')) value = value[1..];
        if (!UsernamePattern().IsMatch(value))
            throw new ArgumentException("Enter a public channel username (4–32 letters, digits or underscores). Private invites and post URLs are unsupported.");
        return value.ToLowerInvariant();
    }
}
