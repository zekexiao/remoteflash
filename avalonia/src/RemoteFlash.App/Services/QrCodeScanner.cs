using SkiaSharp;
using ZXing;
using ZXing.Common;

namespace RemoteFlash.App.Services;

/// <summary>
/// Decodes a QR code from an image chosen by the user (a screenshot or a
/// photo of the other device's QR code). Android supplies the image bytes via
/// PlatformFeatures.PickQrImage; desktop uses Avalonia's file picker.
/// </summary>
public static class QrCodeScanner
{
    public static string? Decode(byte[] image)
    {
        if (image.Length == 0)
            return null;
        try
        {
            using SKBitmap? decoded = SKBitmap.Decode(image);
            if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
                return null;
            SKBitmap source = decoded;
            SKBitmap? converted = null;
            if (decoded.ColorType != SKColorType.Bgra8888)
            {
                converted = decoded.Copy(SKColorType.Bgra8888);
                if (converted is not null)
                    source = converted;
            }
            try
            {
                int stride = source.RowBytes;
                int rowSize = source.Width * 4;
                byte[] pixels = new byte[rowSize * source.Height];
                if (stride == rowSize)
                {
                    Marshal.Copy(source.GetPixels(), pixels, 0, pixels.Length);
                }
                else
                {
                    IntPtr pointer = source.GetPixels();
                    for (int y = 0; y < source.Height; y++)
                        Marshal.Copy(pointer + y * stride, pixels, y * rowSize, rowSize);
                }
                var luminance = new RGBLuminanceSource(pixels, source.Width, source.Height,
                    RGBLuminanceSource.BitmapFormat.BGRA32);
                var reader = new BarcodeReaderGeneric
                {
                    Options = new DecodingOptions
                    {
                        PossibleFormats = [BarcodeFormat.QR_CODE],
                        TryHarder = true,
                    },
                };
                return reader.Decode(luminance)?.Text;
            }
            finally
            {
                converted?.Dispose();
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException
                                          or ExternalException or TypeInitializationException)
        {
            return null;
        }
    }

    public static async Task<byte[]?> PickImageAsync(TopLevel? topLevel)
    {
        if (PlatformFeatures.PickQrImage is { } pick)
            return await pick().ConfigureAwait(false);
        if (topLevel?.StorageProvider is not { CanOpen: true } storage)
            return null;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Strings.ScanQrCode,
            AllowMultiple = false,
            FileTypeFilter = [FilePickerFileTypes.ImageAll],
        }).ConfigureAwait(false);
        if (files.Count == 0)
            return null;
        await using var stream = await files[0].OpenReadAsync().ConfigureAwait(false);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory).ConfigureAwait(false);
        return memory.ToArray();
    }

    // Picks an image and decodes its QR text. Returns an empty error when the
    // picker was cancelled; otherwise Text and Error are mutually exclusive.
    public static async Task<(string? Text, string Error)> ScanAsync(TopLevel? topLevel)
    {
        byte[]? image;
        try
        {
            image = await PickImageAsync(topLevel);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return (null, Strings.QrCodeNoResult);
        }
        if (image is null)
            return (null, "");
        string? text = Decode(image);
        return string.IsNullOrWhiteSpace(text) ? (null, Strings.QrCodeNoResult) : (text, "");
    }
}
