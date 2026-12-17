using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class ImeTextModelTests
{
    [Fact]
    public void ComposingUpdatesWaitWithoutReachingHost()
    {
        var model = new ImeTextModel();

        Assert.Equal("", model.SetComposingText("n", 1));
        Assert.Equal("", model.SetComposingText("ni", 1));
        Assert.Equal("", model.SetComposingText("nihao", 1));
        Assert.Equal("nihao", model.Text);
        Assert.Equal(0, model.ComposingStart);
        Assert.Equal(5, model.ComposingEnd);

        Assert.Equal("你好", model.CommitText("你好", 1));
        Assert.Equal("你好", model.Text);
        Assert.Equal(-1, model.ComposingStart);
        Assert.Equal(-1, model.ComposingEnd);
    }

    [Fact]
    public void ConsecutiveCompositionsOnlySendFinalText()
    {
        var model = new ImeTextModel();

        Assert.Equal("你好", model.CommitText("你好", 1));
        Assert.Equal("", model.SetComposingText("shi", 1));
        Assert.Equal("", model.SetComposingText("shijie", 1));
        Assert.Equal("世界", model.CommitText("世界", 1));
        Assert.Equal("你好世界", model.Text);
    }

    [Fact]
    public void CandidateReplacementDoesNotDuplicateCommittedText()
    {
        var model = new ImeTextModel();

        Assert.Equal("abc", model.CommitText("abc", 1));
        Assert.Equal("", model.SetComposingText("xyz", 1));
        Assert.Equal("", model.SetComposingText("xy", 1));
        Assert.Equal("ABC", model.CommitText("ABC", 1));
        Assert.Equal("abcABC", model.Text);
    }

    [Fact]
    public void FinishComposingCommitsPreviewOnce()
    {
        var model = new ImeTextModel();

        Assert.Equal("", model.SetComposingText("ni", 1));
        Assert.Equal("ni", model.FinishComposingText());
        Assert.Equal(-1, model.ComposingStart);
        Assert.Equal("", model.FinishComposingText());
        Assert.Equal("ni", model.Text);
    }

    [Fact]
    public void ReditingComposedRegionReplacesHostText()
    {
        var model = new ImeTextModel();

        Assert.Equal("hello", model.CommitText("hello", 1));
        Assert.Equal("", model.SetComposingRegion(0, 5));
        Assert.Equal("", model.SetComposingText("hell", 1));
        Assert.Equal("\b\b\b\b\bworld", model.CommitText("world", 1));
        Assert.Equal("world", model.Text);
    }

    [Fact]
    public void BackspaceEnterAndTabStayOrderedWithCommits()
    {
        var model = new ImeTextModel();

        Assert.Equal("abc", model.CommitText("abc", 1));
        Assert.Equal("\b", model.Backspace());
        Assert.Equal("de", model.CommitText("de", 1));
        Assert.Equal("\n", model.Enter());
        Assert.Equal("\t", model.Tab());
        Assert.Equal("\b", model.Backspace());
        Assert.Equal("abde\n", model.Text);
    }

    [Fact]
    public void BackspaceDeletesCompositionLocallyWithoutHostInput()
    {
        var model = new ImeTextModel();

        Assert.Equal("", model.SetComposingText("ni", 1));
        Assert.Equal("", model.Backspace());
        Assert.Equal("n", model.Text);
        Assert.Equal(0, model.ComposingStart);
        Assert.Equal(1, model.ComposingEnd);
        Assert.Equal("你", model.CommitText("你", 1));
    }

    [Fact]
    public void DeleteSurroundingTextEmitsBackspaceForCommittedTextOnly()
    {
        var model = new ImeTextModel();

        Assert.Equal("你好", model.CommitText("你好", 1));
        Assert.Equal("\b", model.DeleteSurroundingText(1, 0));
        Assert.Equal("你", model.Text);
        Assert.Equal("世", model.CommitText("世", 1));
        Assert.Equal("\b", model.Backspace());

        var empty = new ImeTextModel();
        Assert.Equal("", empty.DeleteSurroundingText(1, 0));
        Assert.Equal("", empty.Text);
        Assert.Equal("\b", empty.Backspace());
    }

    [Fact]
    public void DeleteSurroundingTextInsideComposingDeletesPreviewOnly()
    {
        var model = new ImeTextModel();

        Assert.Equal("", model.SetComposingText("ni", 1));
        Assert.Equal("", model.DeleteSurroundingText(1, 0));
        Assert.Equal("n", model.Text);
        Assert.Equal(0, model.ComposingStart);
        Assert.Equal(1, model.ComposingEnd);
        Assert.Equal("你", model.CommitText("你", 1));

        var afterCommit = new ImeTextModel();
        Assert.Equal("abc", afterCommit.CommitText("abc", 1));
        Assert.Equal("", afterCommit.SetComposingText("ni", 1));
        Assert.Equal("", afterCommit.DeleteSurroundingText(1, 0));
        Assert.Equal("abcn", afterCommit.Text);
        Assert.Equal(3, afterCommit.ComposingStart);
        Assert.Equal(4, afterCommit.ComposingEnd);
        Assert.Equal("好", afterCommit.CommitText("好", 1));
    }

    [Fact]
    public void DeleteSurroundingTextDoesNotEmitForPreviewDeletionPastBufferStart()
    {
        var model = new ImeTextModel();

        Assert.Equal("", model.SetComposingText("n", 1));
        Assert.Equal("", model.DeleteSurroundingText(2, 0));
        Assert.Equal("", model.Text);
        Assert.Equal(-1, model.ComposingStart);
    }

    [Fact]
    public void DeleteSurroundingTextBeforeAndAfterUsesSelection()
    {
        var model = new ImeTextModel();

        Assert.Equal("abcd", model.CommitText("abcd", 1));
        model.SetSelection(2, 2);
        Assert.Equal("\b\b\bd", model.DeleteSurroundingText(1, 1));
        Assert.Equal("ad", model.Text);
        Assert.Equal(1, model.SelectionStart);

        var afterOnly = new ImeTextModel();
        Assert.Equal("abcd", afterOnly.CommitText("abcd", 1));
        afterOnly.SetSelection(1, 1);
        Assert.Equal("\b\b\bcd", afterOnly.DeleteSurroundingText(0, 1));
        Assert.Equal("acd", afterOnly.Text);
        Assert.Equal(1, afterOnly.SelectionStart);
    }

    [Fact]
    public void DeleteSurroundingTextInCodePointsRespectsSurrogateBoundaries()
    {
        var model = new ImeTextModel();

        Assert.Equal("a😀bc", model.CommitText("a😀bc", 1));
        model.SetSelection(4, 4);
        Assert.Equal("\b\b", model.DeleteSurroundingTextInCodePoints(1, 1));
        Assert.Equal("a😀", model.Text);
    }

    [Fact]
    public void DeleteSurroundingTextInCodePointsHandlesSurrogatePairs()
    {
        var model = new ImeTextModel();

        Assert.Equal("😀", model.CommitText("😀", 1));
        Assert.Equal("\b", model.DeleteSurroundingTextInCodePoints(1, 0));
        Assert.Equal("", model.Text);
    }

    [Fact]
    public void CommitPreservesControlCharactersForHostMapping()
    {
        var model = new ImeTextModel();

        Assert.Equal("a\n\tb", model.CommitText("a\n\tb", 1));
        Assert.Equal("a\n\tb", model.Text);
    }

    [Fact]
    public void EmitInsideCompositionDoesNotCommitPreview()
    {
        var model = new ImeTextModel();

        Assert.Equal("ab", model.CommitText("ab", 1));
        Assert.Equal("", model.SetComposingText("ni", 1));
        // Enter/Tab finish the active composition first, then add the key.
        Assert.Equal("ni\n", model.Enter());
        Assert.Equal("abni\n", model.Text);
    }

    [Fact]
    public void ReplaceTextClearsComposingAndReplacesSelection()
    {
        var model = new ImeTextModel();

        Assert.Equal("abcd", model.CommitText("abcd", 1));
        Assert.Equal("\b\b\bXYd", model.ReplaceText(1, 3, "XY", 1));
        Assert.Equal("aXYd", model.Text);
        Assert.Equal(-1, model.ComposingStart);
        Assert.Equal(-1, model.ComposingEnd);
        Assert.Equal(3, model.SelectionStart);
    }

    [Fact]
    public void CommitAndComposeReplaceNonEmptySelection()
    {
        var commit = new ImeTextModel();
        Assert.Equal("abcd", commit.CommitText("abcd", 1));
        commit.SetSelection(1, 3);
        Assert.Equal("\b\b\bXd", commit.CommitText("X", 1));
        Assert.Equal("aXd", commit.Text);
        Assert.Equal(2, commit.SelectionStart);
        Assert.Equal(-1, commit.ComposingStart);

        var compose = new ImeTextModel();
        Assert.Equal("abcd", compose.CommitText("abcd", 1));
        compose.SetSelection(1, 3);
        Assert.Equal("", compose.SetComposingText("XY", 1));
        Assert.Equal("aXYd", compose.Text);
        Assert.Equal(1, compose.ComposingStart);
        Assert.Equal(3, compose.ComposingEnd);
        Assert.Equal("", compose.DeleteSurroundingText(1, 0));
        Assert.Equal("aXd", compose.Text);
        Assert.Equal("\b\b\bZd", compose.CommitText("Z", 1));
        Assert.Equal("aZd", compose.Text);
        Assert.Equal(2, compose.SelectionStart);
    }

    [Fact]
    public void BackspaceDeletesWholeSurrogatePair()
    {
        var model = new ImeTextModel();

        Assert.Equal("a😀b", model.CommitText("a😀b", 1));
        Assert.Equal("\b", model.Backspace());
        Assert.Equal("a😀", model.Text);
        Assert.Equal("\b", model.Backspace());
        Assert.Equal("a", model.Text);
    }

    [Fact]
    public void DeleteForwardDeletesNextRuneIncludingSurrogatePair()
    {
        var model = new ImeTextModel();

        Assert.Equal("a😀b", model.CommitText("a😀b", 1));
        model.SetSelection(1, 1);
        Assert.Equal("\b\bb", model.DeleteForward());
        Assert.Equal("ab", model.Text);
        Assert.Equal(1, model.SelectionStart);

        model.SetSelection(2, 2);
        Assert.Equal("", model.DeleteForward());
        Assert.Equal("ab", model.Text);
    }

    [Fact]
    public void ResetDiscardsUnfinishedCompositionAndMirror()
    {
        var model = new ImeTextModel();

        Assert.Equal("ab", model.CommitText("ab", 1));
        Assert.Equal("", model.SetComposingText("ni", 1));
        model.Reset();

        Assert.Equal("", model.Text);
        Assert.Equal(0, model.SelectionStart);
        Assert.Equal(0, model.SelectionEnd);
        Assert.Equal(-1, model.ComposingStart);
        Assert.Equal(-1, model.ComposingEnd);
        // The host mirror was cleared too, so the new session does not try to
        // backspace the previous session's committed text.
        Assert.Equal("x", model.CommitText("x", 1));
        Assert.Equal("x", model.Text);
    }
}
