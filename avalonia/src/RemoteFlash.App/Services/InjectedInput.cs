using System.Runtime.InteropServices;

namespace RemoteFlash.App.Services;

// The host stamps every synthesized input event with this tag in dwExtraInfo.
// A client that runs on the same desktop as the host (loopback testing)
// otherwise receives the host's injected clicks as user input and sends them
// straight back, turning one click into an endless click storm. The keyboard
// hook solves the same problem by letting LLKHF_INJECTED events through, so the
// pointer path needs the matching check.
public static class InjectedInput
{
    // Keep in sync with kInjectedInputTag in host/input_inject.h.
    internal const long Tag = 0x52464C4D;

    // True while the pointer event being raised came from the host's own
    // injection. Safe to call from any platform; it only does something on
    // Windows.
    public static bool IsEcho()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        return (GetMessageExtraInfo().ToInt64() & 0xFFFFFFFFL) == Tag;
    }

    // Pointer handlers drop events while watching or while re-receiving the
    // host's own injected input.
    public static bool ShouldIgnorePointerInput(bool watchMode) => watchMode || IsEcho();

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();
}
