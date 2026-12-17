
namespace RemoteFlash.App.Services;

// IME composition produces an ever-changing whole string. The host mirrors
// the same edit stream, so sending the diff from the previous snapshot to the
// new one converges on exactly the text the user committed, without exposing
// intermediate composition state as extra characters.
public static class TextSync
{
    public static string BuildEdit(string oldText, string newText)
    {
        var oldRunes = oldText.EnumerateRunes().ToArray();
        var newRunes = newText.EnumerateRunes().ToArray();
        var common = 0;
        while (common < oldRunes.Length && common < newRunes.Length && oldRunes[common] == newRunes[common])
            ++common;

        var builder = new StringBuilder();
        builder.Append('\b', oldRunes.Length - common);
        foreach (var rune in newRunes.AsSpan(common))
            builder.Append(rune.ToString());
        return builder.ToString();
    }

    // Splits UTF-16 text at 256-unit boundaries without cutting a surrogate
    // pair. The native side treats each chunk as one ordered Edit/CommitText
    // message, so chunks must stay below the reliable message limit.
    public static IEnumerable<string> Chunk(string value, int maxUnits = 256)
    {
        var start = 0;
        while (start < value.Length)
        {
            var end = start + maxUnits;
            if (end >= value.Length)
            {
                yield return value[start..];
                yield break;
            }
            if (char.IsHighSurrogate(value[end - 1]))
            {
                --end;
                if (end == start)
                    end = start + maxUnits;
            }
            yield return value[start..end];
            start = end;
        }
    }
}
