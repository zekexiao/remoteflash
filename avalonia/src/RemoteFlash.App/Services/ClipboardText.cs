namespace RemoteFlash.App.Services;

public static class ClipboardText
{
    public static async Task<bool> CopyAsync(TopLevel? topLevel, string? text)
    {
        if (string.IsNullOrEmpty(text) || topLevel?.Clipboard is not { } clipboard)
            return false;
        await clipboard.SetTextAsync(text);
        return true;
    }

    public static async Task<string?> PasteAsync(TopLevel? topLevel)
    {
        if (topLevel?.Clipboard is not { } clipboard)
            return null;
        var text = await clipboard.TryGetTextAsync();
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
