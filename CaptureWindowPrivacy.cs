using System.Runtime.InteropServices;

namespace LanCast;

public static class CaptureWindowPrivacy
{
    public static bool TryExcludeFromScreenCapture(IntPtr window) =>
        window != IntPtr.Zero && SetWindowDisplayAffinity(window, 0x00000011);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
}
