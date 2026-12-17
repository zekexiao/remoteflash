
namespace RemoteFlash.App;

// W3C PhysicalKey -> USB HID keyboard usage. remoteflash's host consumes HID
// usages, so the shared UI never depends on Windows scan codes or the user's
// layout. Returns 0 for keys the host does not need.
public static class PhysicalKeyMap
{
    public const int KeyboardPage = 0x07;

    public static int ToHidUsage(PhysicalKey key) => key switch
    {
        >= PhysicalKey.A and <= PhysicalKey.Z => 0x04 + ((int)key - (int)PhysicalKey.A),
        >= PhysicalKey.Digit1 and <= PhysicalKey.Digit9 => 0x1E + ((int)key - (int)PhysicalKey.Digit1),
        PhysicalKey.Digit0 => 0x27,
        PhysicalKey.Enter => 0x28,
        PhysicalKey.Escape => 0x29,
        PhysicalKey.Backspace => 0x2A,
        PhysicalKey.Tab => 0x2B,
        PhysicalKey.Space => 0x2C,
        PhysicalKey.Minus => 0x2D,
        PhysicalKey.Equal => 0x2E,
        PhysicalKey.BracketLeft => 0x2F,
        PhysicalKey.BracketRight => 0x30,
        PhysicalKey.Backslash => 0x31,
        PhysicalKey.Semicolon => 0x33,
        PhysicalKey.Quote => 0x34,
        PhysicalKey.Backquote => 0x35,
        PhysicalKey.Comma => 0x36,
        PhysicalKey.Period => 0x37,
        PhysicalKey.Slash => 0x38,
        PhysicalKey.CapsLock => 0x39,
        >= PhysicalKey.F1 and <= PhysicalKey.F12 => 0x3A + ((int)key - (int)PhysicalKey.F1),
        >= PhysicalKey.F13 and <= PhysicalKey.F24 => 0x68 + ((int)key - (int)PhysicalKey.F13),
        PhysicalKey.PrintScreen => 0x46,
        PhysicalKey.ScrollLock => 0x47,
        PhysicalKey.Pause => 0x48,
        PhysicalKey.Insert => 0x49,
        PhysicalKey.Home => 0x4A,
        PhysicalKey.PageUp => 0x4B,
        PhysicalKey.Delete => 0x4C,
        PhysicalKey.End => 0x4D,
        PhysicalKey.PageDown => 0x4E,
        PhysicalKey.ArrowRight => 0x4F,
        PhysicalKey.ArrowLeft => 0x50,
        PhysicalKey.ArrowDown => 0x51,
        PhysicalKey.ArrowUp => 0x52,
        PhysicalKey.NumLock => 0x53,
        PhysicalKey.NumPadDivide => 0x54,
        PhysicalKey.NumPadMultiply => 0x55,
        PhysicalKey.NumPadSubtract => 0x56,
        PhysicalKey.NumPadAdd => 0x57,
        PhysicalKey.NumPadEnter => 0x58,
        >= PhysicalKey.NumPad1 and <= PhysicalKey.NumPad9 => 0x59 + ((int)key - (int)PhysicalKey.NumPad1),
        PhysicalKey.NumPad0 => 0x62,
        PhysicalKey.NumPadDecimal => 0x63,
        PhysicalKey.ContextMenu => 0x65,
        PhysicalKey.NumPadEqual => 0x67,
        PhysicalKey.ControlLeft => 0xE0,
        PhysicalKey.ShiftLeft => 0xE1,
        PhysicalKey.AltLeft => 0xE2,
        PhysicalKey.MetaLeft => 0xE3,
        PhysicalKey.ControlRight => 0xE4,
        PhysicalKey.ShiftRight => 0xE5,
        PhysicalKey.AltRight => 0xE6,
        PhysicalKey.MetaRight => 0xE7,
        _ => 0,
    };
}
