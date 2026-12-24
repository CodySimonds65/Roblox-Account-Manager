using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RobloxAltClient.Plugins;
using RobloxAltClient.Services;

namespace RobloxAltClient.SmokeTests;

[TestClass]
public sealed class RobloxTrayHandoffTests
{
    private const string Idle = "[FLog::Systray] Starting background update timers";
    private const string Forward = "[FLog::Output] NoReload Detector: WebPlay NoReload with Tray only!";
    private const string Open = "[FLog::Systray] User open main window and stay in tray mode for 4750 seconds";
    private const string Launch = "[FLog::LogWin32BTId] LogWin32BTId, App, web launch, websiteBTId is 123";
    private readonly DateTime _request = new(2026, 12, 24, 7, 18, 56, DateTimeKind.Utc);
    private readonly string _root = Directory.CreateTempSubdirectory("RAM-tray-").FullName;
    private ObservedRobloxProcess Player => new(100, _request.AddSeconds(-4754).Ticks, @"C:\Roblox\RobloxPlayerBeta.exe");
    private string Session => Path.Combine(_root, "0.751.1.1_20261224T055946Z_Player_ABCD_last.log");
    private string Sender => Path.Combine(_root, "0.751.1.1_20261224T071856Z_Player_CDEF_last.log");
    private string Line(int ms, string marker) =>
        $"{_request.AddMilliseconds(ms):yyyy-MM-ddTHH:mm:ss.fffZ},0.1,1234,6,Info {marker}\n";

    [TestInitialize]
    public void SetUp() => File.WriteAllText(Session, Line(-4750000, Idle));

    [TestCleanup]
    public void CleanUp() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void VerifiedTrayTransferUsesTheNormalStartupInterval()
    {
        var handoff = RobloxTrayHandoff.Capture(_root, _request, [Player]);
        Assert.IsNotNull(handoff);
        var snapshot = new MainWindow.RobloxProcessSnapshot(_request, [Player], [Player.Pid], handoff);
        File.WriteAllText(Sender, Line(107, Forward));
        File.AppendAllText(Session, Line(342, Open));
        Assert.IsFalse(snapshot.IsLaunchCandidate(Player, 42));
        File.AppendAllText(Session, Line(365, Launch));
        Assert.IsFalse(snapshot.IsLaunchCandidate(Player, 0));
        Assert.IsTrue(snapshot.IsLaunchCandidate(Player, 42));
        var tracker = new RobloxStartupTracker<ObservedRobloxProcess>();
        Assert.IsFalse(tracker.Observe(Player, TimeSpan.Zero));
        Assert.IsTrue(tracker.Observe(Player, TimeSpan.FromSeconds(8)));
        Assert.IsFalse(handoff.Matches(Player with { StartTimeUtcTicks = Player.StartTimeUtcTicks + 1 }, 42));
        Assert.IsFalse(handoff.Matches(Player with { ExecutablePath = @"C:\other\RobloxPlayerBeta.exe" }, 42));
        Assert.IsFalse(handoff.Matches(Player with { Pid = 200 }, 42));
        Assert.IsFalse(handoff.Matches(Player, 0));
    }

    [TestMethod]
    public void ExistingPlayerIsExcludedWithoutATrayBaseline()
    {
        var snapshot = new MainWindow.RobloxProcessSnapshot(_request, [Player], [Player.Pid], null);
        Assert.IsFalse(snapshot.IsLaunchCandidate(Player, 42));
        Assert.IsFalse(snapshot.IsLaunchCandidate(Player with { Pid = 123 }, 42));
        Assert.IsTrue(snapshot.IsLaunchCandidate(Player with { Pid = 123, StartTimeUtcTicks = _request.AddSeconds(1).Ticks }, 0));
    }

    [TestMethod]
    public void AmbiguousOrAlreadyOpenPlayersAreNeverSelected()
    {
        Assert.IsNull(RobloxTrayHandoff.Capture(_root, _request, []));
        Assert.IsNull(RobloxTrayHandoff.Capture(_root, _request, [Player, Player with { Pid = 200 }]));
        File.Copy(Session, Session.Replace("ABCD", "ABCE"));
        Assert.IsNull(RobloxTrayHandoff.Capture(_root, _request, [Player]));
        File.Delete(Session.Replace("ABCD", "ABCE"));
        File.AppendAllText(Session, Line(-5000, Open));
        Assert.IsNull(RobloxTrayHandoff.Capture(_root, _request, [Player]));
    }

    [TestMethod]
    [DataRow(-200, 342)]
    [DataRow(107, -10)]
    [DataRow(107, 6000)]
    [DataRow(500, 342)]
    public void StaleDelayedOrReversedHandoffsAreRejected(int sent, int opened)
    {
        var handoff = RobloxTrayHandoff.Capture(_root, _request, [Player]);
        Assert.IsNotNull(handoff);
        File.WriteAllText(Sender, Line(sent, Forward));
        File.AppendAllText(Session, Line(opened, Open) + Line(opened + 1, Launch));
        Assert.IsFalse(handoff.Matches(Player, 42));
    }

    [TestMethod]
    public void PreviouslyWrittenEventsAndManualWindowOpensDoNotCount()
    {
        File.AppendAllText(Session, Line(0, Open) + Line(0, Launch) + Line(0, Idle));
        var handoff = RobloxTrayHandoff.Capture(_root, _request, [Player]);
        Assert.IsNotNull(handoff);
        File.WriteAllText(Sender, Line(0, Forward));
        Assert.IsFalse(handoff.Matches(Player, 42));
        File.AppendAllText(Session, Line(342, Open));
        Assert.IsFalse(handoff.Matches(Player, 42));
    }

    [TestMethod]
    public void MissingOrConflictingLauncherLogsCannotClaimAPlayer()
    {
        var handoff = RobloxTrayHandoff.Capture(_root, _request, [Player]);
        Assert.IsNotNull(handoff);
        File.AppendAllText(Session, Line(342, Open) + Line(365, Launch));
        Assert.IsFalse(handoff.Matches(Player, 42));
        File.WriteAllText(Sender, Line(100, Forward));
        File.Copy(Sender, Sender.Replace("CDEF", "CDEE"));
        Assert.IsFalse(handoff.Matches(Player, 42));
        File.Delete(Session);
        Assert.IsFalse(handoff.Matches(Player, 42));
    }

    [TestMethod]
    public void RegisteredPlayerCannotBeClaimedByAnotherAccount()
    {
        using var registry = new RunningAccountRegistry(_root);
        using var current = Process.GetCurrentProcess();
        registry.Register(new() { Id = "first" }, current);
        Assert.IsTrue(registry.IsProcessRegistered(current.Id));
        Assert.Throws<InvalidOperationException>(() => registry.Register(new() { Id = "second" }, current));
        Assert.AreEqual("first", registry.Snapshot().Single().AccountId);
    }
}
