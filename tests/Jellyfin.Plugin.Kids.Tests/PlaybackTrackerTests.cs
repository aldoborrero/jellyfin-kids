using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kids.Allowance;
using Jellyfin.Plugin.Kids.Enforcement;
using Jellyfin.Plugin.Kids.Hosted;
using Jellyfin.Plugin.Kids.Profiles;
using Jellyfin.Plugin.Kids.Stats;
using Jellyfin.Plugin.Kids.Storage;
using Jellyfin.Plugin.Kids.Tests.Fakes;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Kids.Tests;

/// <summary>
/// Playback events from the session manager, through the tracker, to the daily screen time and the watch log.
/// </summary>
public sealed class PlaybackTrackerTests : IAsyncDisposable
{
    private readonly TempFolder _folder = new();
    private readonly KidsDatabase _db;
    private readonly FakeUserDirectory _users = new();
    private readonly FakeTimeProvider _time = new() { Now = new DateTimeOffset(2026, 11, 19, 17, 0, 0, TimeSpan.Zero) };
    private readonly FakeKidsSettings _settings = new() { AdvancedStats = true };
    private readonly KidRoster _roster = new();
    private readonly UsageStore _usageStore;
    private readonly StatsStore _statsStore;
    private readonly KidProfileService _profiles;
    private readonly UsageService _usage;
    private readonly WatchLog _watch;
    private readonly FakeSessionManager _sessions = FakeSessionManager.Create();
    private readonly ListLogger<PlaybackTracker> _logger = new();
    private readonly EnforcementState _enforcement;
    private readonly PlaybackEnforcer _enforcer;
    private readonly PlaybackTracker _tracker;
    private readonly Guid _kid = Guid.NewGuid();
    private readonly Episode _episode = new() { Id = Guid.NewGuid(), Name = "Taxi", SeriesId = Guid.NewGuid(), SeriesName = "Bluey", ParentIndexNumber = 2, IndexNumber = 5 };

    public PlaybackTrackerTests()
    {
        _db = new KidsDatabase(_folder.Path, NullLogger<KidsDatabase>.Instance);
        _usageStore = new UsageStore(_db);
        _statsStore = new StatsStore(_db);
        _profiles = new KidProfileService(new KidProfileStore(_db), _users, new FakePickCatalog(), new FakeLiveTvChannelCatalog(), _roster);
        _usage = new UsageService(_usageStore, _profiles, _settings, _time, NullLogger<UsageService>.Instance);
        _watch = new WatchLog(_statsStore, _roster, _settings, NullLogger<WatchLog>.Instance);
        var control = new FakePlaybackControl();
        _enforcement = new EnforcementState(_roster, _settings, control);
        _enforcer = new PlaybackEnforcer(_enforcement, control, new DeliveryRegistry(), _settings, _time, NullLogger<PlaybackEnforcer>.Instance) { MessageGrace = TimeSpan.Zero };
        _tracker = new PlaybackTracker(_sessions.Manager, _roster, _profiles, _db, _usage, _watch, _enforcement, _enforcer, _time, _logger);
        _users.Users.Add(_kid);
    }

    public async ValueTask DisposeAsync()
    {
        _tracker.Dispose();
        _watch.Dispose();
        _usage.Dispose();
        _db.Dispose();
        _folder.Dispose();
        await Task.CompletedTask;
    }

    private async Task StartAsync()
    {
        Assert.Equal(SaveOutcome.Saved, (await _profiles.SaveAsync(_kid, 0, new KidProfileInput())).Outcome);
        await _tracker.StartAsync(TestContext.Current.CancellationToken);
    }

    private SessionInfo Session() => new(_sessions.Manager, NullLogger.Instance)
    {
        Id = "tv-session",
        UserId = _kid,
        DeviceName = "Salón TV",
        Client = "Peke"
    };

    // Start, a minute of progress reports, stop: what a TV sends for one minute of an episode
    private void PlayOneMinute(BaseItem item)
    {
        var session = Session();
        _sessions.SendStart(new PlaybackProgressEventArgs { Session = session, Item = item, PlaySessionId = "play-1" });
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = item, PlaySessionId = "play-1" });
        }

        _sessions.SendStopped(new PlaybackStopEventArgs { Session = session, Item = item, PlaySessionId = "play-1" });
    }

    [Fact]
    public async Task PlaybackEvents_ReachTheScreenTimeAndTheWatchLog()
    {
        await StartAsync();

        PlayOneMinute(_episode);
        await _tracker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(60_000, await _usageStore.GetUsedMsAsync(_kid, "2026-11-19"));
        var segment = Assert.Single(await _statsStore.ReadSegmentsAsync(_kid, "2026-11-19", "2026-11-19", TestContext.Current.CancellationToken));
        Assert.Equal(60, segment.Seconds);
        Assert.Equal("Taxi", segment.Item.ItemName);
        Assert.Equal("Bluey", segment.Item.SeriesName);
        Assert.Equal("Salón TV", segment.Device);
        Assert.Equal("Peke", segment.Client);
        Assert.Equal(0, _watch.OpenCount);
    }

    [Fact]
    public async Task WatchLogFailure_NeverStopsTheScreenTimeCount()
    {
        await StartAsync();

        // Jellyfin has no item kind for this type, so reading it for the watch log throws
        PlayOneMinute(new UnknownKindItem { Id = Guid.NewGuid(), Name = "Odd" });
        await _tracker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(60_000, await _usageStore.GetUsedMsAsync(_kid, "2026-11-19"));
        Assert.Empty(await _statsStore.ReadSegmentsAsync(_kid, "2026-11-19", "2026-11-19", TestContext.Current.CancellationToken));
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task TurnedOffDuringPlayback_TheStopStillEndsAndWritesTheSegment()
    {
        await StartAsync();
        var session = Session();
        _sessions.SendStart(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });
        _time.Advance(TimeSpan.FromSeconds(30));
        _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });

        _settings.AdvancedStats = false;
        _time.Advance(TimeSpan.FromSeconds(30));
        _sessions.SendStopped(new PlaybackStopEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });
        await _tracker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, _watch.OpenCount);
        Assert.Equal(60_000, await _usageStore.GetUsedMsAsync(_kid, "2026-11-19"));
        Assert.Equal(30, Assert.Single(await _statsStore.ReadSegmentsAsync(_kid, "2026-11-19", "2026-11-19", TestContext.Current.CancellationToken)).Seconds);
    }

    [Fact]
    public async Task EnforcementEndsAPlayback_TheWatchLogSegmentEndsWithTheScreenTime_AndALateReportDoesNotReopenIt()
    {
        await StartAsync();
        var session = Session();
        _sessions.SendStart(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });
        _time.Advance(TimeSpan.FromSeconds(30));
        _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });

        // Time's up: enforcement ends the playback one second after the last report
        _settings.EnforcementEnabled = true;
        _enforcement.SetKid(_kid, new KidBudget(new DateOnly(2026, 11, 19), 0, 0, 0), null, null);
        _time.Advance(TimeSpan.FromSeconds(1));
        await _enforcer.OnPlayback(KidSession.From(session), automated: false);
        Assert.Equal(0, _watch.OpenCount);

        // The client's report that crossed the stop, the server's Stop without a play session, then a minute of
        // automatic progress from the session the server shows playing again
        _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });
        _sessions.SendStopped(new PlaybackStopEventArgs { Session = session, Item = _episode });
        for (var i = 0; i < 60; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1", IsAutomated = true });
        }

        Assert.Equal(0, _watch.OpenCount);
        await _tracker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(31_000, await _usageStore.GetUsedMsAsync(_kid, "2026-11-19"));
        var segment = Assert.Single(await _statsStore.ReadSegmentsAsync(_kid, "2026-11-19", "2026-11-19", TestContext.Current.CancellationToken));
        Assert.Equal(31, segment.Seconds);
        Assert.Equal(_time.Now.AddSeconds(-60), segment.EndedAt);
        Assert.Equal("Salón TV", segment.Device);
    }

    // 30 s of the episode, then time's up: enforcement ends the playback one second after the last report, and the
    // client's report that crossed the stop arrives with the server's Stop without a play session
    private async Task<SessionInfo> PlayThenCutAsync()
    {
        await StartAsync();
        var session = Session();
        _sessions.SendStart(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });
        _time.Advance(TimeSpan.FromSeconds(30));
        _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });

        _settings.EnforcementEnabled = true;
        _enforcement.SetKid(_kid, new KidBudget(new DateOnly(2026, 11, 19), 0, 0, 0), null, null);
        _time.Advance(TimeSpan.FromSeconds(1));
        await _enforcer.OnPlayback(KidSession.From(session), automated: false);
        _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });
        _sessions.SendStopped(new PlaybackStopEventArgs { Session = session, Item = _episode });
        return session;
    }

    private async Task<WatchSegment[]> SegmentsAsync()
    {
        var segments = await _statsStore.ReadSegmentsAsync(_kid, "2026-11-19", "2026-11-19", TestContext.Current.CancellationToken);
        return [.. segments.OrderBy(s => s.StartedAt)];
    }

    [Fact]
    public async Task EnforcementTurnedOffAfterTheCut_TheSessionShownPlayingCountsNothing()
    {
        var session = await PlayThenCutAsync();

        // What a parent turning enforcement off does: no sweep stops the session again, so the server's automatic
        // progress runs until its idle check
        _settings.EnforcementEnabled = false;
        for (var i = 0; i < 300; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1", IsAutomated = true });
        }

        await _tracker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(31_000, await _usageStore.GetUsedMsAsync(_kid, "2026-11-19"));
        Assert.Equal(31, Assert.Single(await SegmentsAsync()).Seconds);
    }

    [Fact]
    public async Task ANewStartAfterTheCut_OpensAFreshSegmentWithItsOwnItem()
    {
        var session = await PlayThenCutAsync();

        // A bonus, and the kid starts a film on the same TV
        _enforcement.SetKid(_kid, new KidBudget(new DateOnly(2026, 11, 19), 31_000, 0, 60), null, null);
        var film = new Movie { Id = Guid.NewGuid(), Name = "Totoro" };
        _time.Advance(TimeSpan.FromSeconds(30));
        _sessions.SendStart(new PlaybackProgressEventArgs { Session = session, Item = film, PlaySessionId = "play-2" });
        _time.Advance(TimeSpan.FromSeconds(20));
        _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = film, PlaySessionId = "play-2" });
        _sessions.SendStopped(new PlaybackStopEventArgs { Session = session, Item = film, PlaySessionId = "play-2" });
        await _tracker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(51_000, await _usageStore.GetUsedMsAsync(_kid, "2026-11-19"));
        var segments = await SegmentsAsync();
        Assert.Equal([("Taxi", 31), ("Totoro", 20)], segments.Select(s => (s.Item.ItemName, s.Seconds)));
        Assert.NotEqual(segments[0].PlaybackId, segments[1].PlaybackId);
    }

    [Fact]
    public async Task AClientThatPlaysOnAfterTheCut_IsCountedAgain_OnceItReportsPastTheWindow()
    {
        var session = await PlayThenCutAsync();

        // The client ignored the stop and keeps playing the same playback, without a new start; a bonus lifts the
        // denial. Its reports count again from the first one past the window
        _enforcement.SetKid(_kid, new KidBudget(new DateOnly(2026, 11, 19), 31_000, 0, 60), null, null);
        for (var i = 0; i < 8; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            _sessions.SendProgress(new PlaybackProgressEventArgs { Session = session, Item = _episode, PlaySessionId = "play-1" });
        }

        await _tracker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(31_000 + 70_000, await _usageStore.GetUsedMsAsync(_kid, "2026-11-19"));
        Assert.Equal([31, 70], (await SegmentsAsync()).Select(s => s.Seconds));
    }

    private sealed class UnknownKindItem : Video
    {
    }
}
