using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RobloxAccountManager.Platform.Windows;

public static class WindowsProcessImage
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    // MainModule needs VM read access, which can be denied for a live player.
    // Bind the image query to the same creation time as the Process wrapper.
    public static string? GetPath(Process process)
    {
        var started = process.StartTime.ToUniversalTime().Ticks;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
        if (handle == 0) return null;
        try { return GetPath(handle, started); }
        finally { CloseHandle(handle); }
    }

    public static string? GetPath(nint handle, long expectedStartTimeUtcTicks)
    {
        if (!GetProcessTimes(handle, out var created, out _, out _, out _) ||
            DateTime.FromFileTimeUtc(created).Ticks != expectedStartTimeUtcTicks)
            return null;

        var buffer = new StringBuilder(512);
        var length = buffer.Capacity;
        if (QueryFullProcessImageName(handle, 0, buffer, ref length))
            return buffer.ToString();

        const int errorInsufficientBuffer = 122;
        if (Marshal.GetLastWin32Error() != errorInsufficientBuffer) return null;
        length = buffer.EnsureCapacity(32768);
        return QueryFullProcessImageName(handle, 0, buffer, ref length) ? buffer.ToString() : null;
    }

    [DllImport("kernel32.dll")]
    private static extern nint OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(nint handle, out long created, out long exited,
        out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(nint handle, int flags, StringBuilder path, ref int length);
}
