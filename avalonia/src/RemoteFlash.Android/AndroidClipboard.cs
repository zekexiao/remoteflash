using Android.Content;
using Android.Graphics;
using Android.Provider;
using RemoteFlash.App.Services;
using RemoteFlash.Native;
using System.Text;

namespace RemoteFlash.Android;

// Android clipboard access for images and rich text. Both hooks are installed
// here and only reachable from the explicit "send clipboard" / "copy remote
// clipboard" user actions (the background clipboard timer never runs on
// Android), which preserves the platform's user-triggered clipboard contract.
public static class AndroidClipboard
{
    private const int MaxPngBytes = 16 * 1024 * 1024;
    private const int MaxHtmlPayloadBytes = 57344;

    public static void Install(Context context)
    {
        PlatformFeatures.ReadClipboard = () => Task.FromResult(Read(context));
        PlatformFeatures.ApplyClipboard = update => Task.FromResult(Apply(context, update));
    }

    private static ClipboardUpdate? Read(Context context)
    {
        try
        {
            var manager = context.GetSystemService(Context.ClipboardService) as ClipboardManager;
            var clip = manager?.PrimaryClip;
            if (clip is null || clip.ItemCount <= 0)
                return null;
            for (var i = 0; i < clip.ItemCount; ++i)
            {
                var item = clip.GetItemAt(i);
                if (item is null)
                    continue;
                var html = item.HtmlText;
                var text = item.Text;
                if (!string.IsNullOrEmpty(html))
                {
                    var plain = !string.IsNullOrEmpty(text) ? text : StripHtml(html);
                    var payload = EncodeHtml(plain ?? "", html);
                    if (payload is not null && payload.Length <= MaxHtmlPayloadBytes)
                        return new ClipboardUpdate(ClipboardMode.Html, payload, FallbackText: plain);
                }
                if (!string.IsNullOrEmpty(text))
                    return new ClipboardUpdate(ClipboardMode.Text, Encoding.UTF8.GetBytes(text));
                var uri = item.Uri ?? item.Intent?.Data;
                if (uri is not null && ReadImage(context, uri) is { } png)
                    return new ClipboardUpdate(ClipboardMode.Png, png);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or InvalidOperationException or Java.Lang.Exception)
        {
            // Clipboard access failures are transient while another app owns
            // the clipboard; the action simply reports unavailable.
        }
        return null;
    }

    private static byte[]? ReadImage(Context context, global::Android.Net.Uri uri)
    {
        using var input = context.ContentResolver?.OpenInputStream(uri);
        if (input is null)
            return null;
        using var memory = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read <= 0)
                break;
            if (memory.Length + read > MaxPngBytes)
                return null;
            memory.Write(buffer, 0, read);
        }
        var bytes = memory.ToArray();
        if (bytes.Length == 0)
            return null;
        if (IsPng(bytes))
            return bytes;
        using var source = new MemoryStream(bytes, writable: false);
        using var bitmap = BitmapFactory.DecodeStream(source);
        if (bitmap is null)
            return null;
        using var encoded = new MemoryStream();
        if (!bitmap.Compress(Bitmap.CompressFormat.Png!, 100, encoded))
            return null;
        return encoded.ToArray();
    }

    private static bool IsPng(byte[] bytes) =>
        bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
        bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    private static bool Apply(Context context, ClipboardUpdate update)
    {
        try
        {
            var manager = context.GetSystemService(Context.ClipboardService) as ClipboardManager;
            if (manager is null)
                return false;
            switch (update.Mode)
            {
                case ClipboardMode.Text:
                    manager.PrimaryClip = ClipData.NewPlainText("remoteflash", Encoding.UTF8.GetString(update.Data));
                    return true;
                case ClipboardMode.Clear:
                    manager.ClearPrimaryClip();
                    return true;
                case ClipboardMode.Html:
                    if (!TryDecodeHtml(update.Data, out var plain, out var html))
                        return false;
                    manager.PrimaryClip = ClipData.NewHtmlText("remoteflash", plain, html);
                    return true;
                case ClipboardMode.Png:
                    return ApplyImage(context, manager, update.Data);
                default:
                    return false;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or InvalidOperationException or Java.Lang.Exception)
        {
            return false;
        }
    }

    private static bool ApplyImage(Context context, ClipboardManager manager, byte[] png)
    {
        if (png.Length == 0 || png.Length > MaxPngBytes || !IsPng(png))
            return false;
        var resolver = context.ContentResolver;
        if (resolver is null)
            return false;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var values = new ContentValues();
            var name = $"remoteflash-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.png";
            values.Put(MediaStore.IMediaColumns.DisplayName, name);
            values.Put(MediaStore.IMediaColumns.MimeType, "image/png");
            values.Put(MediaStore.IMediaColumns.RelativePath, "Pictures/remoteflash");
            values.Put(MediaStore.IMediaColumns.IsPending, 1);
            global::Android.Net.Uri? uri = null;
            var published = false;
            try
            {
                uri = resolver.Insert(MediaStore.Images.Media.ExternalContentUri!, values);
                if (uri is null)
                    return false;
                using (var output = resolver.OpenOutputStream(uri))
                {
                    if (output is null)
                        return false;
                    output.Write(png, 0, png.Length);
                }
                values.Clear();
                values.Put(MediaStore.IMediaColumns.IsPending, 0);
                resolver.Update(uri, values, null, null);
                published = true;
                manager.PrimaryClip = ClipData.NewUri(resolver, "remoteflash image", uri);
                return true;
            }
            finally
            {
                if (!published && uri is not null)
                {
                    try
                    {
                        resolver.Delete(uri, null, null);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
        // API 28: insert through the legacy media API and hand the item URI
        // to the clipboard; no storage permission is needed for our own item.
        using var bitmap = BitmapFactory.DecodeByteArray(png, 0, png.Length);
        if (bitmap is null)
            return false;
        var url = MediaStore.Images.Media.InsertImage(resolver, bitmap, "remoteflash", null);
        if (string.IsNullOrEmpty(url))
            return false;
        var legacyUri = global::Android.Net.Uri.Parse(url);
        if (legacyUri is null)
            return false;
        manager.PrimaryClip = ClipData.NewUri(resolver, "remoteflash image", legacyUri);
        return true;
    }

    private static byte[]? EncodeHtml(string plain, string html)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plain);
        var htmlBytes = Encoding.UTF8.GetBytes(html);
        if (plainBytes.Length > ushort.MaxValue || htmlBytes.Length == 0 ||
            plainBytes.Length + htmlBytes.Length + 2 > MaxHtmlPayloadBytes)
            return null;
        var payload = new byte[plainBytes.Length + htmlBytes.Length + 2];
        payload[0] = (byte)(plainBytes.Length & 0xFF);
        payload[1] = (byte)(plainBytes.Length >> 8);
        Buffer.BlockCopy(plainBytes, 0, payload, 2, plainBytes.Length);
        Buffer.BlockCopy(htmlBytes, 0, payload, 2 + plainBytes.Length, htmlBytes.Length);
        return payload;
    }

    private static bool TryDecodeHtml(byte[] data, out string plain, out string html)
    {
        plain = "";
        html = "";
        if (data.Length < 3)
            return false;
        var plainLen = data[0] | (data[1] << 8);
        if (plainLen > data.Length - 2 || 2 + plainLen >= data.Length)
            return false;
        plain = Encoding.UTF8.GetString(data, 2, plainLen);
        html = Encoding.UTF8.GetString(data, 2 + plainLen, data.Length - 2 - plainLen);
        return html.Length > 0;
    }

    private static string StripHtml(string html)
    {
        var builder = new StringBuilder(html.Length);
        var inTag = false;
        foreach (var ch in html)
        {
            if (ch == '<')
            {
                inTag = true;
                continue;
            }
            if (ch == '>')
            {
                inTag = false;
                continue;
            }
            if (!inTag)
                builder.Append(ch);
        }
        return builder.ToString()
            .Replace("&nbsp;", " ")
            .Replace("&amp;", "&")
            .Replace("&lt;", "<")
            .Replace("&gt;", ">")
            .Replace("&quot;", "\"")
            .Replace("&#39;", "'");
    }
}
