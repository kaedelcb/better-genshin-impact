using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BgiCoordinatorServer.Models;

namespace MultiplayerHoeingAssistant.Services;

internal static class MemberAvatarPictures
{
    private static readonly ConcurrentDictionary<string, BitmapSource> Characters = new();
    private static readonly ConcurrentDictionary<string, Task<BitmapSource>> Custom = new();
    private static readonly HttpClient SystemProxy = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly HttpClient NoProxy = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };

    public static BitmapSource Character(string id) => Characters.GetOrAdd(id, key =>
    {
        using var stream = typeof(MemberAvatarPictures).Assembly.GetManifestResourceStream($"LocalBrowser/gengdi-avatars/{key}.png")
            ?? throw new InvalidOperationException("此角色头像不在当前版本中");
        return Decode(stream);
    });

    public static async Task<BitmapSource> LoadCustomAsync(string server, string id, bool bypassProxy)
    {
        if (!MemberAvatarCatalog.IsCustom(id) || !RoomServerAddress.TryNormalize(server, out var normalized))
            throw new InvalidOperationException("头像来源无效");
        var url = normalized.TrimEnd('/') + "/api/member-avatars/" + id + ".png";
        var key = (bypassProxy ? "direct:" : "proxy:") + url;
        if (Custom.Count > 512) Custom.Clear();
        var task = Custom.GetOrAdd(key, _ => FetchAsync(url, bypassProxy));
        try { return await task; }
        catch { Custom.TryRemove(new KeyValuePair<string, Task<BitmapSource>>(key, task)); throw; }
    }

    private static async Task<BitmapSource> FetchAsync(string url, bool bypassProxy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var client = bypassProxy ? NoProxy : SystemProxy;
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > 67_000 || response.Content.Headers.ContentType?.MediaType != "image/png")
            throw new InvalidDataException("头像响应格式无效");
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var data = new MemoryStream();
        var buffer = new byte[4096];
        int amount;
        while ((amount = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
        {
            if (data.Length + amount > 67_000) throw new InvalidDataException("头像响应过大");
            data.Write(buffer, 0, amount);
        }
        // 先检查 PNG 固定头和尺寸，再交给 WPF 解码，避免异常图片消耗大量内存。
        var header = data.GetBuffer();
        if (data.Length < 33 || !header.AsSpan(0, 8).SequenceEqual(new byte[] {137, 80, 78, 71, 13, 10, 26, 10})
            || System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4)) != MemberAvatarCatalog.Size
            || System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4)) != MemberAvatarCatalog.Size)
            throw new InvalidDataException("头像尺寸或格式无效");
        data.Position = 0;
        var bitmap = Decode(data);
        if (bitmap.PixelWidth != MemberAvatarCatalog.Size || bitmap.PixelHeight != MemberAvatarCatalog.Size)
            throw new InvalidDataException("头像尺寸无效");
        return bitmap;
    }

    private static BitmapSource Decode(Stream stream)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    // 只在 PC 解码原图，自动居中裁成方形。服务器接收无元数据的固定大小像素。
    public static BitmapSource ReadCustom(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 20 * 1024 * 1024) throw new InvalidDataException("图片不能超过 20 MB");
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder or BmpBitmapDecoder or GifBitmapDecoder))
            throw new InvalidDataException("请选择 PNG、JPG、BMP 或 GIF 图片");
        var frame = decoder.Frames[0];
        if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0 || (long)frame.PixelWidth * frame.PixelHeight > 40_000_000)
            throw new InvalidDataException("图片尺寸过大");
        // 在流关闭前完成解码；选择窗口支持调整方形裁剪位置和缩放。
        var image = new WriteableBitmap(frame);
        image.Freeze();
        return image;
    }

    public static BitmapSource Crop(BitmapSource source, double zoom, double horizontal, double vertical)
    {
        int side = Math.Max(1, (int)(Math.Min(source.PixelWidth, source.PixelHeight) / zoom));
        int x = (int)((source.PixelWidth - side) * horizontal), y = (int)((source.PixelHeight - side) * vertical);
        var cropped = new CroppedBitmap(source, new Int32Rect(x, y, side, side));
        var scale = (double)MemberAvatarCatalog.Size / side;
        var resized = new TransformedBitmap(cropped, new ScaleTransform(scale, scale));
        var converted = new FormatConvertedBitmap(resized, PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        return converted;
    }

    public static byte[] Pixels(BitmapSource image)
    {
        var bytes = new byte[MemberAvatarCatalog.PixelBytes];
        image.CopyPixels(bytes, MemberAvatarCatalog.Size * 4, 0);
        for (var i = 0; i < bytes.Length; i += 4) (bytes[i], bytes[i + 2]) = (bytes[i + 2], bytes[i]);
        return bytes;
    }
}
