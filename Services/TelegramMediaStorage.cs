using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace cd_newsfeed.Services;

public sealed record StoredTelegramImage(string FileName, string ThumbnailName, string MimeType, int Width, int Height, long FileSize);

public interface ITelegramMediaStorage
{
    Task<StoredTelegramImage> StoreAsync(Func<Stream, CancellationToken, Task> download, CancellationToken ct);
    string? GetPath(string fileName);
    long GetUsageBytes();
    Task<int> CleanupAsync(IReadOnlySet<string> retained, CancellationToken ct);
}

public sealed partial class LocalTelegramMediaStorage(IOptions<TelegramOptions> settings, IHostEnvironment environment) : ITelegramMediaStorage
{
    [GeneratedRegex("^[a-f0-9]{64}(-thumb)?\\.(webp|png)$", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();

    private string Root
    {
        get
        {
            var root = Path.GetFullPath(settings.Value.MediaStoragePath, environment.ContentRootPath);
            var webRoot = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "wwwroot"));
            if (root.Equals(webRoot, StringComparison.OrdinalIgnoreCase) || root.StartsWith(webRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Telegram media must be outside wwwroot.");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public async Task<StoredTelegramImage> StoreAsync(Func<Stream, CancellationToken, Task> download, CancellationToken ct)
    {
        var options = settings.Value;
        using var input = new LimitedImageStream(Math.Clamp(options.MaxImageSizeMB, 1, 50) * 1024L * 1024L, ct);
        await download(input, ct);
        ct.ThrowIfCancellationRequested();
        if (input.Length == 0) throw new InvalidDataException("Empty Telegram image.");
        using var data = SKData.CreateCopy(input.ToArray());
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid Telegram image.");
        if (codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp))
            throw new InvalidDataException("Unsupported image format. Only Telegram photo media is supported.");
        if (codec.FrameCount > 1) throw new InvalidDataException("Animated media requires a future media adapter; it is never flattened.");
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > Math.Clamp(options.MaxImagePixels, 1_000_000, 80_000_000))
            throw new InvalidDataException("Image dimensions exceed the configured limit.");
        using var bitmap = new SKBitmap(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) throw new InvalidDataException("Malformed or truncated Telegram image.");
        // Re-encode every file to remove external payloads/metadata. Never resize the full news graphic.
        using var image = SKImage.FromBitmap(bitmap);
        input.Position = 0;
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
        var webp = options.EnableImageOptimization;
        var extension = webp ? ".webp" : ".png";
        var filename = hash + extension;
        var thumbnailName = hash + "-thumb" + extension;
        await SaveAtomicAsync(image, filename, webp, ct);
        var scale = Math.Min(1d, 640d / Math.Max(bitmap.Width, bitmap.Height));
        using var thumbnailBitmap = bitmap.Resize(new SKImageInfo(Math.Max(1, (int)(bitmap.Width * scale)), Math.Max(1, (int)(bitmap.Height * scale))), new SKSamplingOptions(SKFilterMode.Linear))
            ?? throw new InvalidDataException("Cannot generate image thumbnail.");
        using var thumbnail = SKImage.FromBitmap(thumbnailBitmap);
        await SaveAtomicAsync(thumbnail, thumbnailName, webp, ct);
        return new(filename, thumbnailName, webp ? "image/webp" : "image/png", image.Width, image.Height, new FileInfo(GetPath(filename)!).Length);
    }

    private async Task SaveAtomicAsync(SKImage image, string name, bool webp, CancellationToken ct)
    {
        var path = GetPath(name)!;
        if (File.Exists(path)) return;
        var temporary = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using var pixels = image.PeekPixels();
            using var encoded = webp ? pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 100)) : image.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded == null) throw new InvalidDataException("Cannot encode Telegram image.");
            await using (var output = File.Create(temporary)) await encoded.AsStream().CopyToAsync(output, ct);
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public string? GetPath(string fileName)
    {
        if (!FileNamePattern().IsMatch(fileName)) return null;
        var path = Path.Combine(Root, fileName);
        // Managed media files may not be symlinks or reparse points.
        return File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ? null : path;
    }

    public long GetUsageBytes() => Directory.Exists(Root) ? Directory.EnumerateFiles(Root).Sum(path => new FileInfo(path).Length) : 0;

    public Task<int> CleanupAsync(IReadOnlySet<string> retained, CancellationToken ct)
    {
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(Root))
        {
            ct.ThrowIfCancellationRequested();
            if (!retained.Contains(Path.GetFileName(path)) && File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddHours(-24) &&
                !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            { File.Delete(path); count++; }
        }
        return Task.FromResult(count);
    }
}

public sealed class LimitedImageStream(long limit, CancellationToken cancellationToken) : MemoryStream
{
    private void Validate(int count)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Position + count > limit) throw new InvalidDataException("Telegram image exceeds the configured file size limit.");
    }
    public override void Write(byte[] buffer, int offset, int count) { Validate(count); base.Write(buffer, offset, count); }
    public override void Write(ReadOnlySpan<byte> buffer) { Validate(buffer.Length); base.Write(buffer); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Validate(count); return base.WriteAsync(buffer, offset, count, ct); }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { Validate(buffer.Length); return base.WriteAsync(buffer, ct); }
    public override void SetLength(long value) { if (value > limit) throw new InvalidDataException("Telegram image is too large."); base.SetLength(value); }
}
