using System.Globalization;
using System.Text;

namespace RobloxAltClient.Services;

internal readonly record struct ObservedRobloxProcess(int Pid, long StartTimeUtcTicks, string ExecutablePath);

/// <summary>
/// Web Play can close its short-lived launcher and wake an existing tray
/// player. A visible window alone is never evidence of a launch.
/// </summary>
internal sealed class RobloxTrayHandoff
{
    private const int MaxBytes = 128 * 1024;
    private const string TrayIdle = "[FLog::Systray] Starting background update timers";
    private const string TrayOpened = "[FLog::Systray] User open main window and stay in tray mode";
    private const string Forwarded = "[FLog::Output] NoReload Detector: WebPlay NoReload with Tray only";
    private const string WebLaunch = "[FLog::LogWin32BTId] LogWin32BTId, App, web launch, websiteBTId is ";
    private readonly string _sessionPath;
    private readonly long _offset;
    private readonly DateTime _requestedUtc;
    private bool _confirmed;

    internal ObservedRobloxProcess Player { get; }

    private RobloxTrayHandoff(ObservedRobloxProcess player, string path, long offset, DateTime requestedUtc)
    {
        Player = player;
        _sessionPath = path;
        _offset = offset;
        _requestedUtc = requestedUtc;
    }

    internal static RobloxTrayHandoff? Capture(string directory, DateTime requestedUtc,
        IReadOnlyCollection<ObservedRobloxProcess> unownedWindowlessPlayers)
    {
        if (unownedWindowlessPlayers.Count != 1) return null;
        var player = unownedWindowlessPlayers.Single();
        var start = new DateTime(player.StartTimeUtcTicks, DateTimeKind.Utc);
        if (requestedUtc - start <= RobloxLogAutopsy.MaximumLogCreationDelay) return null;

        try
        {
            var session = RobloxLogAutopsy.FindSessionLog(directory, start, requestedUtc, requireUnique: true);
            if (session is null) return null;
            using var stream = OpenLog(session.Path);
            var offset = stream.Length;
            var tail = ReadBlock(stream, Math.Max(0, offset - MaxBytes), offset);
            var idle = tail.LastIndexOf(TrayIdle, StringComparison.Ordinal);
            if (idle < 0 || tail.LastIndexOf(TrayOpened, StringComparison.Ordinal) > idle) return null;
            return new RobloxTrayHandoff(player, session.Path, offset, requestedUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal bool Matches(ObservedRobloxProcess current, nint window)
    {
        if (current != Player || window == 0) return false;
        if (_confirmed) return true;
        try
        {
            // Read only bytes appended since dispatch. Require both ends of
            // the transfer and never retain or log the URI or browser ID.
            using var session = OpenLog(_sessionPath);
            if (session.Length <= _offset) return false;
            var resumed = ReadBlock(session, _offset, session.Length);
            var opened = FindEvent(resumed, TrayOpened);
            if (opened is null || FindEvent(resumed, WebLaunch) is not { } web || web < opened) return false;

            var sender = RobloxLogAutopsy.FindSessionLog(Path.GetDirectoryName(_sessionPath)!,
                _requestedUtc, _requestedUtc, requireUnique: true);
            if (sender is null || sender.Path == _sessionPath) return false;
            using var launcher = OpenLog(sender.Path);
            var sent = FindEvent(ReadBlock(launcher, 0, launcher.Length), Forwarded);
            _confirmed = sent is not null && sent <= opened && opened - sent <= TimeSpan.FromSeconds(5);
            return _confirmed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private DateTime? FindEvent(string text, string marker)
    {
        foreach (var line in text.Split('\n'))
        {
            if (!line.Contains(marker, StringComparison.Ordinal) || line.Length < 25 || line[24] != ',') continue;
            if (DateTime.TryParseExact(line.AsSpan(0, 24), "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var timestamp) && timestamp >= _requestedUtc.AddMilliseconds(-1)
                    && timestamp <= _requestedUtc.AddSeconds(15))
                return timestamp;
        }
        return null;
    }

    private static FileStream OpenLog(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string ReadBlock(FileStream stream, long offset, long end)
    {
        stream.Position = offset;
        var bytes = new byte[(int)Math.Min(end - offset, MaxBytes)];
        stream.ReadExactly(bytes);
        return Encoding.UTF8.GetString(bytes);
    }
}
