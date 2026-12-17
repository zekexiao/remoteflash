using System.Text;

namespace RemoteFlash.App.Services;

public enum ImeKey
{
    Backspace,
    Enter,
    Tab,
    ForwardDelete,
}

// Local text model for an Android IME connection. Composition previews
// (setComposingText) stay in this mirror and are never sent to the host; only
// final commits, finishComposingText and structural edits produce host input.
// The return value of each method is the ordered host input for that call:
// final text plus '\b' (Backspace), '\n' (Enter) and '\t' (Tab), matching
// rf_post_text.
public sealed class ImeTextModel
{
    private string _text = "";
    private int _selectionStart;
    private int _selectionEnd;
    private int _composingStart = -1;
    private int _composingEnd = -1;
    // Text from this IME session that the host already has. BuildEdit against
    // this mirror turns a final local change into ordered backspaces and text.
    private string _hostText = "";

    public string Text => _text;
    public int SelectionStart => _selectionStart;
    public int SelectionEnd => _selectionEnd;
    public int ComposingStart => _composingStart;
    public int ComposingEnd => _composingEnd;

    public void Reset()
    {
        _text = "";
        _selectionStart = 0;
        _selectionEnd = 0;
        _composingStart = -1;
        _composingEnd = -1;
        _hostText = "";
    }

    private (int Start, int End) ComposingRange()
    {
        if (_composingStart < 0 || _composingEnd < 0)
            return (-1, -1);
        var start = Math.Clamp(Math.Min(_composingStart, _composingEnd), 0, _text.Length);
        var end = Math.Clamp(Math.Max(_composingStart, _composingEnd), 0, _text.Length);
        return (start, end);
    }

    private (int Start, int End) SelectionRange()
    {
        var start = Math.Clamp(Math.Min(_selectionStart, _selectionEnd), 0, _text.Length);
        var end = Math.Clamp(Math.Max(_selectionStart, _selectionEnd), 0, _text.Length);
        return (start, end);
    }

    private static int CursorAfterInsert(int start, int insertedLength, int newCursorPosition)
    {
        // Android: > 0 is relative to the end of the committed text minus one
        // (1 means after the text); <= 0 is relative to its start.
        long cursor = newCursorPosition > 0
            ? (long)start + insertedLength + (newCursorPosition - 1)
            : (long)start + newCursorPosition;
        if (cursor < 0)
            return 0;
        return cursor > int.MaxValue ? int.MaxValue : (int)cursor;
    }

    private string SyncTarget(string target)
    {
        var edit = TextSync.BuildEdit(_hostText, target);
        _hostText = target;
        return edit;
    }

    private string SyncCommittedChange(string before, string after)
    {
        if (string.Equals(before, after, StringComparison.Ordinal))
            return "";
        var edit = TextSync.BuildEdit(before, after);
        _hostText = ApplyHostEdit(_hostText, edit);
        return edit;
    }

    // Applies an ordered edit (backspaces plus appended text) to the suffix we
    // believe the host holds. Normally before == _hostText and the result is
    // target; when a pending composition replaced committed text, applying only
    // this deletion keeps that pending replacement for commit time.
    private static string ApplyHostEdit(string hostText, string edit)
    {
        if (string.IsNullOrEmpty(edit))
            return hostText;
        var builder = new StringBuilder(hostText);
        foreach (var rune in edit.EnumerateRunes())
        {
            if (rune.Value == '\b')
            {
                if (builder.Length == 0)
                    continue;
                var start = builder.Length - 1;
                if (start > 0 && char.IsLowSurrogate(builder[start]) && char.IsHighSurrogate(builder[start - 1]))
                    start--;
                builder.Length = start;
            }
            else
            {
                builder.Append(rune.ToString());
            }
        }
        return builder.ToString();
    }

    private string CommittedTarget()
    {
        var (start, end) = ComposingRange();
        if (start < 0 || end <= start)
            return _text;
        return _text[..start] + _text[end..];
    }

    public string SetComposingText(string text, int newCursorPosition)
    {
        var (start, end) = ComposingRange();
        if (start < 0)
            (start, end) = SelectionRange();
        _text = _text[..start] + text + _text[end..];
        if (text.Length == 0)
        {
            _composingStart = -1;
            _composingEnd = -1;
        }
        else
        {
            _composingStart = start;
            _composingEnd = start + text.Length;
        }
        var cursor = Math.Clamp(CursorAfterInsert(start, text.Length, newCursorPosition), 0, _text.Length);
        _selectionStart = cursor;
        _selectionEnd = cursor;
        // Composition preview stays local; the host sees nothing.
        return "";
    }

    public string SetComposingRegion(int start, int end)
    {
        var a = Math.Clamp(Math.Min(start, end), 0, _text.Length);
        var b = Math.Clamp(Math.Max(start, end), 0, _text.Length);
        _composingStart = a;
        _composingEnd = b;
        return "";
    }

    public void SetSelection(int start, int end)
    {
        var len = _text.Length;
        if (start < 0 || end < 0 || start > len || end > len)
            return;
        _selectionStart = start;
        _selectionEnd = end;
    }

    public string CommitText(string text, int newCursorPosition)
    {
        var (start, end) = ComposingRange();
        if (start < 0)
            (start, end) = SelectionRange();
        _text = _text[..start] + text + _text[end..];
        _composingStart = -1;
        _composingEnd = -1;
        var cursor = Math.Clamp(CursorAfterInsert(start, text.Length, newCursorPosition), 0, _text.Length);
        _selectionStart = cursor;
        _selectionEnd = cursor;
        return SyncTarget(_text);
    }

    public string FinishComposingText()
    {
        var (start, _) = ComposingRange();
        _composingStart = -1;
        _composingEnd = -1;
        if (start < 0)
            return "";
        // The preview is now final text; the host mirror picks up whatever part
        // of it was not already committed (and replaces it if it replaced
        // previously committed text).
        return SyncTarget(_text);
    }

    public string ReplaceText(int start, int end, string text, int newCursorPosition)
    {
        var a = Math.Clamp(Math.Min(start, end), 0, _text.Length);
        var b = Math.Clamp(Math.Max(start, end), 0, _text.Length);
        _text = _text[..a] + text + _text[b..];
        _composingStart = -1;
        _composingEnd = -1;
        var cursor = Math.Clamp(CursorAfterInsert(a, text.Length, newCursorPosition), 0, _text.Length);
        _selectionStart = cursor;
        _selectionEnd = cursor;
        return SyncTarget(_text);
    }

    public string DeleteSurroundingText(int beforeLength, int afterLength) =>
        DeleteSurroundingTextCore(beforeLength, afterLength, codePoints: false);

    public string DeleteSurroundingTextInCodePoints(int beforeLength, int afterLength) =>
        DeleteSurroundingTextCore(beforeLength, afterLength, codePoints: true);

    private string DeleteSurroundingTextCore(int beforeLength, int afterLength, bool codePoints)
    {
        var original = _text;
        var a = Math.Clamp(Math.Min(_selectionStart, _selectionEnd), 0, original.Length);
        var b = Math.Clamp(Math.Max(_selectionStart, _selectionEnd), 0, original.Length);
        var committedBefore = CommittedTarget();

        // Delete around the selection (a/b) without expanding to the composing
        // span: Backspace-like deletes inside a preview edit the preview only.
        var delStart = a;
        if (beforeLength > 0)
        {
            delStart = codePoints
                ? FindIndexBackward(original, a, beforeLength)
                : Math.Max(0, a - beforeLength);
            delStart = Math.Clamp(delStart, 0, a);
        }

        var delAfterEnd = b;
        if (afterLength > 0)
        {
            delAfterEnd = codePoints
                ? FindIndexForward(original, b, afterLength)
                : Math.Min(original.Length, b + afterLength);
            delAfterEnd = Math.Clamp(delAfterEnd, b, original.Length);
        }

        var deletedBefore = a - delStart;
        var deletedAfter = delAfterEnd - b;
        var updated = new StringBuilder(original.Length - deletedBefore - deletedAfter)
            .Append(original, 0, delStart)
            .Append(original, a, b - a)
            .Append(original, delAfterEnd, original.Length - delAfterEnd)
            .ToString();

        var oldSelStart = Math.Clamp(_selectionStart, 0, original.Length);
        var oldSelEnd = Math.Clamp(_selectionEnd, 0, original.Length);
        var oldCompStart = _composingStart;
        var oldCompEnd = _composingEnd;

        int Adjust(int position)
        {
            position = AdjustRemoved(position, delStart, a);
            if (deletedAfter > 0)
            {
                var shiftedStart = b - deletedBefore;
                var shiftedEnd = delAfterEnd - deletedBefore;
                position = AdjustRemoved(position, shiftedStart, shiftedEnd);
            }
            return Math.Clamp(position, 0, updated.Length);
        }

        _text = updated;
        _selectionStart = Adjust(oldSelStart);
        _selectionEnd = Adjust(oldSelEnd);
        if (oldCompStart < 0)
        {
            _composingStart = -1;
            _composingEnd = -1;
        }
        else
        {
            var compStart = Adjust(oldCompStart);
            var compEnd = Adjust(Math.Max(oldCompEnd, oldCompStart));
            if (compEnd <= compStart && oldCompEnd > oldCompStart)
            {
                _composingStart = -1;
                _composingEnd = -1;
            }
            else
            {
                _composingStart = compStart;
                _composingEnd = compEnd;
            }
        }

        // The host only changes when committed text actually changed; deleting
        // composing preview chars leaves the committed target untouched.
        return SyncCommittedChange(committedBefore, CommittedTarget());
    }

    private static int AdjustRemoved(int position, int delStart, int delEnd)
    {
        if (delEnd <= delStart)
            return position;
        if (position <= delStart)
            return position;
        if (position >= delEnd)
            return position - (delEnd - delStart);
        return delStart;
    }

    private static int FindIndexBackward(string text, int from, int codePoints)
    {
        var index = Math.Clamp(from, 0, text.Length);
        while (codePoints > 0 && index > 0)
        {
            if (index >= 2 && char.IsLowSurrogate(text[index - 1]) && char.IsHighSurrogate(text[index - 2]))
                index -= 2;
            else
                index--;
            codePoints--;
        }
        return index;
    }

    private static int FindIndexForward(string text, int from, int codePoints)
    {
        var index = Math.Clamp(from, 0, text.Length);
        while (codePoints > 0 && index < text.Length)
        {
            if (index + 1 < text.Length && char.IsHighSurrogate(text[index]) && char.IsLowSurrogate(text[index + 1]))
                index += 2;
            else
                index++;
            codePoints--;
        }
        return index;
    }

    private static int PreviousRuneStart(string text, int index)
    {
        index = Math.Clamp(index, 0, text.Length);
        if (index >= 2 && char.IsLowSurrogate(text[index - 1]) && char.IsHighSurrogate(text[index - 2]))
            return index - 2;
        return Math.Max(0, index - 1);
    }

    private static int NextRuneEnd(string text, int index)
    {
        index = Math.Clamp(index, 0, text.Length);
        if (index >= text.Length)
            return index;
        if (index + 1 < text.Length && char.IsHighSurrogate(text[index]) && char.IsLowSurrogate(text[index + 1]))
            return index + 2;
        return index + 1;
    }

    private void RemoveRange(int start, int end)
    {
        start = Math.Clamp(start, 0, _text.Length);
        end = Math.Clamp(end, start, _text.Length);
        if (end <= start)
            return;
        _text = _text[..start] + _text[end..];
        _selectionStart = AdjustRemoved(_selectionStart, start, end);
        _selectionEnd = AdjustRemoved(_selectionEnd, start, end);
        if (_composingStart >= 0)
        {
            _composingStart = AdjustRemoved(_composingStart, start, end);
            _composingEnd = AdjustRemoved(_composingEnd, start, end);
            if (_composingEnd <= _composingStart)
            {
                _composingStart = -1;
                _composingEnd = -1;
            }
        }
    }

    public string Backspace()
    {
        var (composingStart, composingEnd) = ComposingRange();
        var selStart = Math.Clamp(Math.Min(_selectionStart, _selectionEnd), 0, _text.Length);
        var selEnd = Math.Clamp(Math.Max(_selectionStart, _selectionEnd), 0, _text.Length);
        var committedBefore = CommittedTarget();

        if (composingStart >= 0 && composingEnd > composingStart &&
            selStart >= composingStart && selEnd <= composingEnd &&
            !(selStart == selEnd && selStart == composingStart))
        {
            int removeStart;
            int removeEnd;
            if (selStart != selEnd)
            {
                removeStart = selStart;
                removeEnd = selEnd;
            }
            else
            {
                removeEnd = selEnd;
                removeStart = Math.Max(composingStart, PreviousRuneStart(_text, removeEnd));
            }
            if (removeEnd > removeStart)
            {
                _composingStart = composingStart;
                _composingEnd = composingEnd;
                RemoveRange(removeStart, removeEnd);
                if (_composingStart >= 0 && _composingEnd <= _composingStart)
                {
                    _composingStart = -1;
                    _composingEnd = -1;
                }
                return "";
            }
        }

        if (selStart != selEnd)
        {
            RemoveRange(selStart, selEnd);
            return SyncCommittedChange(committedBefore, CommittedTarget());
        }

        if (selStart > 0)
        {
            var start = PreviousRuneStart(_text, selStart);
            RemoveRange(start, selStart);
            return SyncCommittedChange(committedBefore, CommittedTarget());
        }

        // Cursor is at the start of the local mirror: forward a backspace so
        // the host can delete text that predates this IME session.
        return "\b";
    }

    public string DeleteForward()
    {
        var (composingStart, composingEnd) = ComposingRange();
        var selStart = Math.Clamp(Math.Min(_selectionStart, _selectionEnd), 0, _text.Length);
        var selEnd = Math.Clamp(Math.Max(_selectionStart, _selectionEnd), 0, _text.Length);
        var committedBefore = CommittedTarget();
        if (selStart != selEnd)
        {
            RemoveRange(selStart, selEnd);
            return SyncCommittedChange(committedBefore, CommittedTarget());
        }
        if (selStart >= _text.Length)
            return "";
        var end = Math.Min(NextRuneEnd(_text, selStart), _text.Length);
        if (composingStart >= 0 && composingEnd > composingStart &&
            selStart >= composingStart && selStart < composingEnd)
        {
            end = Math.Min(end, composingEnd);
            RemoveRange(selStart, end);
            if (_composingStart >= 0 && _composingEnd <= _composingStart)
            {
                _composingStart = -1;
                _composingEnd = -1;
            }
            return "";
        }
        RemoveRange(selStart, end);
        return SyncCommittedChange(committedBefore, CommittedTarget());
    }

    public string InsertFinalText(string text)
    {
        var prefix = "";
        var (composingStart, _) = ComposingRange();
        if (composingStart >= 0)
            prefix = FinishComposingText();
        if (text.Length == 0)
            return prefix;
        var (start, end) = SelectionRange();
        _text = _text[..start] + text + _text[end..];
        _composingStart = -1;
        _composingEnd = -1;
        var cursor = Math.Clamp(start + text.Length, 0, _text.Length);
        _selectionStart = cursor;
        _selectionEnd = cursor;
        return prefix + SyncTarget(_text);
    }

    public string Enter() => InsertFinalText("\n");

    public string Tab() => InsertFinalText("\t");

    public string HandleKey(ImeKey key, bool down)
    {
        if (!down)
            return "";
        return key switch
        {
            ImeKey.Backspace => Backspace(),
            ImeKey.Enter => Enter(),
            ImeKey.Tab => Tab(),
            ImeKey.ForwardDelete => DeleteForward(),
            _ => "",
        };
    }
}
