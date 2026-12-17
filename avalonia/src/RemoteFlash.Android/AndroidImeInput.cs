using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using RemoteFlash.App.Services;

namespace RemoteFlash.Android;

// Android IME bridge: a 1x1 hidden native View owns the InputConnection so the
// IME's composing preview never reaches Avalonia's TextBox (and therefore never
// reaches the host). Only final commits and structural edits are forwarded,
// through ImeTextModel, as ordered host input tokens.
internal sealed class AndroidImeInput : ImeInputBridge
{
    private readonly MainActivity _activity;
    private readonly ImeInputView _view;
    private readonly ImeTextModel _model = new();
    private Action<string>? _send;
    private Action? _dismissed;
    private bool _active;
    private bool _added;
    private bool _suppressFocusLoss;
    private View? _previousFocus;

    internal bool IsActive => _active;

    public AndroidImeInput(MainActivity activity)
    {
        _activity = activity;
        _view = new ImeInputView(activity, this);
        _view.Focusable = true;
        _view.FocusableInTouchMode = true;
        _view.Clickable = false;
        _view.Alpha = 0f;
        _view.SetBackgroundColor(Color.Transparent);
    }

    public void Start(Action<string> send, Action dismissed)
    {
        _send = send;
        _dismissed = dismissed;
        _active = true;
        _model.Reset();
        _view.ResetTracking();
        AttachView();
        _previousFocus = _activity.CurrentFocus;
        _view.RequestFocus();
        var imm = _activity.GetSystemService(Context.InputMethodService) as InputMethodManager;
        // Post so the focus change has been applied before asking the IME to
        // restart and show for the hidden view.
        _view.Post(() =>
        {
            if (!_active)
                return;
            _view.RequestApplyInsets();
            imm?.RestartInput(_view);
            imm?.ShowSoftInput(_view, ShowFlags.Implicit);
        });
    }

    public void Stop()
    {
        _active = false;
        _send = null;
        _dismissed = null;
        _model.Reset();
        _view.ResetTracking();
        var imm = _activity.GetSystemService(Context.InputMethodService) as InputMethodManager;
        var token = _view.WindowToken;
        if (token is not null)
            imm?.HideSoftInputFromWindow(token, HideSoftInputFlags.None);
        if (_view.IsFocused)
        {
            _suppressFocusLoss = true;
            _view.ClearFocus();
            _suppressFocusLoss = false;
        }
        RestorePreviousFocus();
    }

    internal void NotifyDismissed()
    {
        if (!_active)
            return;
        _active = false;
        _send = null;
        _model.Reset();
        var dismissed = _dismissed;
        _dismissed = null;
        // The shared ImeInputSession callback calls Stop synchronously, which
        // hides the keyboard, releases the hidden view's focus and restores the
        // previous focus before SessionView clears its IME state.
        dismissed?.Invoke();
    }

    private void RestorePreviousFocus()
    {
        var previous = _previousFocus;
        _previousFocus = null;
        if (previous is not null && !ReferenceEquals(previous, _view) &&
            previous.WindowToken is not null && previous.RequestFocus())
            return;
        // Focus normally returns to Avalonia's view. If that view is no longer
        // focusable (activity teardown), pick another focusable child so
        // hardware keys do not stay captured by the hidden IME view.
        if (_activity.Window?.DecorView is ViewGroup decor)
            FindFocusable(decor, _view)?.RequestFocus();
    }

    private static View? FindFocusable(View view, View exclude)
    {
        if (!ReferenceEquals(view, exclude) && view.Focusable && view.Visibility == ViewStates.Visible)
            return view;
        if (view is not ViewGroup group)
            return null;
        for (var i = 0; i < group.ChildCount; i++)
        {
            if (FindFocusable(group.GetChildAt(i)!, exclude) is { } found)
                return found;
        }
        return null;
    }

    public void Detach()
    {
        Stop();
        if (_added && _view.Parent is ViewGroup parent)
        {
            parent.RemoveView(_view);
            _added = false;
        }
    }

    private void AttachView()
    {
        if (_added)
            return;
        _activity.AddContentView(_view, new ViewGroup.LayoutParams(1, 1));
        _added = true;
    }

    internal IInputConnection CreateConnection(EditorInfo? outAttrs)
    {
        // A fresh connection means the IME starts from a new local buffer; the
        // host already received every final commit from the previous one.
        _model.Reset();
        if (outAttrs is not null)
        {
            outAttrs.InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine;
            outAttrs.ImeOptions = (ImeFlags)((int)ImeAction.None | (int)ImeFlags.NoExtractUi |
                                             (int)ImeFlags.NoFullscreen);
            outAttrs.InitialSelStart = 0;
            outAttrs.InitialSelEnd = 0;
            outAttrs.InitialCapsMode = 0;
        }
        return new ImeInputConnection(_view, _model, this);
    }

    internal void HandleInput(string input)
    {
        if (!_active || string.IsNullOrEmpty(input) || _send is null)
            return;
        _send(input);
    }

    internal void OnViewFocusLost()
    {
        if (_suppressFocusLoss || !_active)
            return;
        // Losing focus discards an unfinished composition preview and tells the
        // shared layer to close its IME state so video keys work again.
        NotifyDismissed();
    }

    internal bool HandleHardwareKey(KeyEvent e)
    {
        if (!_active)
            return false;
        var down = e.Action == KeyEventActions.Down || e.Action == KeyEventActions.Multiple;
        var key = e.KeyCode;
        switch (key)
        {
            case Keycode.Del:
                if (down)
                    HandleInput(_model.Backspace());
                return true;
            case Keycode.ForwardDel:
                if (down)
                    HandleInput(_model.HandleKey(ImeKey.ForwardDelete, true));
                return true;
            case Keycode.Enter:
            case Keycode.NumpadEnter:
                if (down)
                    HandleInput(_model.Enter());
                return true;
            case Keycode.Tab:
                if (down)
                    HandleInput(_model.Tab());
                return true;
        }

        if (!down)
            return false;
        var meta = e.MetaState;
        if ((meta & (MetaKeyStates.CtrlOn | MetaKeyStates.AltOn | MetaKeyStates.MetaOn)) != 0)
            return false;
        var unicode = e.GetUnicodeChar(meta);
        if (unicode >= 0x20 && unicode != 0x7f && (unicode < 0xD800 || unicode > 0xDFFF))
        {
            HandleInput(_model.InsertFinalText(char.ConvertFromUtf32(unicode)));
            return true;
        }
        return false;
    }
}

internal sealed class ImeInputView : View
{
    private readonly AndroidImeInput _owner;
    private bool _imeWasVisible;

    public ImeInputView(Context context, AndroidImeInput owner) : base(context)
    {
        _owner = owner;
    }

    internal void ResetTracking() => _imeWasVisible = false;

    public override IInputConnection? OnCreateInputConnection(EditorInfo? outAttrs) =>
        _owner.CreateConnection(outAttrs);

    protected override void OnFocusChanged(bool gainFocus, FocusSearchDirection direction, Rect? previouslyFocusedRect)
    {
        base.OnFocusChanged(gainFocus, direction, previouslyFocusedRect);
        if (!gainFocus)
            _owner.OnViewFocusLost();
    }

    public override void OnWindowFocusChanged(bool hasWindowFocus)
    {
        base.OnWindowFocusChanged(hasWindowFocus);
        if (!hasWindowFocus)
            _owner.OnViewFocusLost();
    }

    public override WindowInsets? OnApplyWindowInsets(WindowInsets? insets)
    {
        var result = base.OnApplyWindowInsets(insets);
        if (insets is null || !_owner.IsActive)
            return result;
        bool imeVisible;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            imeVisible = insets.IsVisible(WindowInsets.Type.Ime());
        }
        else
        {
#pragma warning disable CA1422 // SystemWindowInsetBottom is the pre-API-30 IME inset source.
            imeVisible = insets.SystemWindowInsetBottom > 0;
#pragma warning restore CA1422
        }
        if (imeVisible)
        {
            _imeWasVisible = true;
        }
        else if (_imeWasVisible)
        {
            _imeWasVisible = false;
            _owner.NotifyDismissed();
        }
        return result;
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (e is not null && _owner.HandleHardwareKey(e))
            return true;
        return base.OnKeyDown(keyCode, e);
    }

    public override bool OnKeyUp(Keycode keyCode, KeyEvent? e)
    {
        if (e is not null && _owner.HandleHardwareKey(e))
            return true;
        return base.OnKeyUp(keyCode, e);
    }
}

internal sealed class ImeInputConnection : BaseInputConnection
{
    private readonly ImeTextModel _model;
    private readonly AndroidImeInput _owner;

    public ImeInputConnection(View view, ImeTextModel model, AndroidImeInput owner)
        : base(view, true)
    {
        _model = model;
        _owner = owner;
    }

    private void Emit(string edit)
    {
        if (!string.IsNullOrEmpty(edit))
            _owner.HandleInput(edit);
    }

    public override bool SetComposingText(Java.Lang.ICharSequence? text, int newCursorPosition)
    {
        var value = text?.ToString() ?? "";
        bool result = base.SetComposingText(text, newCursorPosition);
        Emit(_model.SetComposingText(value, newCursorPosition));
        return result;
    }

    public override bool SetComposingRegion(int start, int end)
    {
        bool result = base.SetComposingRegion(start, end);
        Emit(_model.SetComposingRegion(start, end));
        return result;
    }

    public override bool FinishComposingText()
    {
        bool result = base.FinishComposingText();
        Emit(_model.FinishComposingText());
        return result;
    }

    public override bool CommitText(Java.Lang.ICharSequence? text, int newCursorPosition)
    {
        var value = text?.ToString() ?? "";
        bool result = base.CommitText(text, newCursorPosition);
        Emit(_model.CommitText(value, newCursorPosition));
        return result;
    }

    public override bool DeleteSurroundingText(int beforeLength, int afterLength)
    {
        bool result = base.DeleteSurroundingText(beforeLength, afterLength);
        Emit(_model.DeleteSurroundingText(beforeLength, afterLength));
        return result;
    }

    public override bool DeleteSurroundingTextInCodePoints(int beforeLength, int afterLength)
    {
        bool result = base.DeleteSurroundingTextInCodePoints(beforeLength, afterLength);
        Emit(_model.DeleteSurroundingTextInCodePoints(beforeLength, afterLength));
        return result;
    }

    public override bool ReplaceText(int start, int end, Java.Lang.ICharSequence? text, int newCursorPosition,
        TextAttribute? textAttribute)
    {
        var value = text?.ToString() ?? "";
        var chars = text ?? new Java.Lang.String(value);
        bool result = true;
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            result = base.ReplaceText(start, end, chars, newCursorPosition, textAttribute);
        Emit(_model.ReplaceText(start, end, value, newCursorPosition));
        return result;
    }

    public override bool SetSelection(int start, int end)
    {
        bool result = base.SetSelection(start, end);
        _model.SetSelection(start, end);
        return result;
    }

    public override bool SendKeyEvent(KeyEvent? e)
    {
        if (e is null)
            return false;
        var down = e.Action == KeyEventActions.Down || e.Action == KeyEventActions.Multiple;
        switch (e.KeyCode)
        {
            case Keycode.Del:
                Emit(_model.HandleKey(ImeKey.Backspace, down));
                return true;
            case Keycode.Enter:
            case Keycode.NumpadEnter:
                Emit(_model.HandleKey(ImeKey.Enter, down));
                return true;
            case Keycode.Tab:
                Emit(_model.HandleKey(ImeKey.Tab, down));
                return true;
            case Keycode.ForwardDel:
                Emit(_model.HandleKey(ImeKey.ForwardDelete, down));
                return true;
        }
        // Leave unmapped key events to the normal dispatch path instead of
        // silently consuming them.
        return base.SendKeyEvent(e);
    }

    public override bool PerformEditorAction(ImeAction actionCode)
    {
        // The default implementation turns an editor action into the enter key.
        Emit(_model.Enter());
        return true;
    }

    public override void CloseConnection()
    {
        // Do not call the base implementation: it calls finishComposingText(),
        // which would leak the unfinished preview when the keyboard closes.
        _model.Reset();
    }
}
