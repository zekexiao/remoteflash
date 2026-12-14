using Avalonia.Input;
using RemoteFlash.App.Views;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class AndroidKeyInputFilterTests
{
    [Theory]
    [InlineData(" ")]
    [InlineData("a")]
    [InlineData("A")]
    [InlineData("1")]
    public void SuppressesPairedTextInputAfterHandledPhysicalKey(string symbol)
    {
        var filter = new SessionView.AndroidKeyInputFilter();

        Assert.NotEqual(0, filter.RecordHandledKeyDown(symbol));
        Assert.True(filter.ConsumeSuppressedText(symbol));
        // Consumed once; a later standalone TextInput with the same text passes through.
        Assert.False(filter.ConsumeSuppressedText(symbol));
    }

    [Theory]
    [InlineData("你好")]
    [InlineData(" ")]
    [InlineData("a")]
    public void AllowsStandaloneImeTextInputWithoutPrecedingPhysicalKey(string text)
    {
        var filter = new SessionView.AndroidKeyInputFilter();

        Assert.False(filter.ConsumeSuppressedText(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\b")]
    [InlineData("\t")]
    [InlineData("\r")]
    [InlineData("\u001B")]
    public void NonPrintableKeyDownDoesNotSuppressFollowingImeText(string? symbol)
    {
        var filter = new SessionView.AndroidKeyInputFilter();

        Assert.Equal(0, filter.RecordHandledKeyDown(symbol));
        Assert.False(filter.ConsumeSuppressedText(" "));
        Assert.False(filter.ConsumeSuppressedText("你好"));
    }

    [Fact]
    public void MismatchedImeTextPassesThroughAndClearsPendingSuppression()
    {
        var filter = new SessionView.AndroidKeyInputFilter();

        filter.RecordHandledKeyDown(" ");
        Assert.False(filter.ConsumeSuppressedText("你好"));
        Assert.False(filter.ConsumeSuppressedText(" "));
    }

    [Fact]
    public void ClearIfGenerationOnlyClearsMatchingKeyDown()
    {
        var filter = new SessionView.AndroidKeyInputFilter();

        var first = filter.RecordHandledKeyDown(" ");
        var second = filter.RecordHandledKeyDown("a");

        filter.ClearIfGeneration(first);
        Assert.True(filter.ConsumeSuppressedText("a"));

        var third = filter.RecordHandledKeyDown(" ");
        filter.ClearIfGeneration(third);
        Assert.False(filter.ConsumeSuppressedText(" "));
    }

    [Fact]
    public void ResetClearsPendingSuppression()
    {
        var filter = new SessionView.AndroidKeyInputFilter();

        filter.RecordHandledKeyDown(" ");
        filter.Reset();

        Assert.False(filter.ConsumeSuppressedText(" "));
    }

    [Theory]
    [InlineData(false, false, PhysicalKey.Space, KeyModifiers.None, false)]
    [InlineData(true, false, PhysicalKey.Space, KeyModifiers.None, true)]
    [InlineData(false, true, PhysicalKey.Space, KeyModifiers.None, true)]
    [InlineData(true, true, PhysicalKey.Space, KeyModifiers.None, true)]
    [InlineData(true, true, PhysicalKey.A, KeyModifiers.None, true)]
    [InlineData(true, true, PhysicalKey.Enter, KeyModifiers.None, false)]
    [InlineData(true, true, PhysicalKey.NumPadEnter, KeyModifiers.None, false)]
    [InlineData(true, true, PhysicalKey.Tab, KeyModifiers.None, false)]
    [InlineData(true, true, PhysicalKey.Enter, KeyModifiers.Shift, true)]
    [InlineData(true, true, PhysicalKey.Enter, KeyModifiers.Control, true)]
    [InlineData(true, true, PhysicalKey.Tab, KeyModifiers.Shift, true)]
    public void IgnoresVideoKeyEventsFromOrWhileImeBoxIsFocusedExceptUnmodifiedEnterAndTab(
        bool imeFocused, bool fromImeBox, PhysicalKey physicalKey, KeyModifiers modifiers, bool expected)
    {
        var filter = new SessionView.AndroidKeyInputFilter();

        Assert.Equal(expected, filter.ShouldIgnoreVideoKey(imeFocused, fromImeBox, physicalKey, modifiers));
    }

    [Fact]
    public void TextOnlySessionDoesNotSuppressPairedTextInput()
    {
        var filter = new SessionView.AndroidKeyInputFilter();

        Assert.Equal(0, filter.RecordHandledKeyDown("a", canUseKeyboard: false));
        Assert.False(filter.ConsumeSuppressedText("a"));
        Assert.Equal(0, filter.RecordHandledKeyDown(" ", canUseKeyboard: false));
        Assert.False(filter.ConsumeSuppressedText(" "));
    }
}
