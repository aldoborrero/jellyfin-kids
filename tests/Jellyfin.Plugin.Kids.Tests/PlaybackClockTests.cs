using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Kids.Allowance;
using Xunit;

namespace Jellyfin.Plugin.Kids.Tests;

public class PlaybackClockTests
{
    private static readonly DateTimeOffset _t0 = new(2026, 10, 18, 9, 0, 0, TimeSpan.Zero);

    private readonly PlaybackClock _clock = new();
    private readonly Guid _alice = Guid.NewGuid();
    private readonly List<(Guid UserId, DateTimeOffset From, DateTimeOffset To)> _counted = [];

    private TimeSpan Total(Guid? userId = null)
        => TimeSpan.FromTicks(_counted.Where(c => userId is null || c.UserId == userId).Sum(c => (c.To - c.From).Ticks));

    private void Send(PlaybackEventKind kind, double atSeconds, bool paused = false, bool automated = false, string session = "s1", string? play = "p1", Guid? owner = null)
        => _counted.AddRange(_clock.Apply(new PlaybackEvent(kind, session, play, owner ?? _alice, paused, automated, _t0.AddSeconds(atSeconds))));

    [Fact]
    public void Playing_CountsWallClock()
    {
        Send(PlaybackEventKind.Start, 0);
        for (var t = 10; t <= 60; t += 10)
        {
            Send(PlaybackEventKind.Progress, t);
        }

        Send(PlaybackEventKind.Stop, 60);

        Assert.Equal(TimeSpan.FromSeconds(60), Total());
        Assert.All(_counted, c => Assert.Equal(_alice, c.UserId));
    }

    [Fact]
    public void SyntheticTicks_Count()
    {
        Send(PlaybackEventKind.Start, 0);
        Send(PlaybackEventKind.Progress, 0);
        for (var t = 1; t <= 30; t++)
        {
            Send(PlaybackEventKind.Progress, t, automated: true);
        }

        Assert.Equal(TimeSpan.FromSeconds(30), Total());
    }

    [Fact]
    public void OneGap_IsCappedAtThirtySeconds()
    {
        Send(PlaybackEventKind.Start, 0);
        Send(PlaybackEventKind.Progress, 300);

        Assert.Equal(TimeSpan.FromSeconds(30), Total());
    }

    [Fact]
    public void PausedTime_DoesNotCount()
    {
        Send(PlaybackEventKind.Start, 0);
        Send(PlaybackEventKind.Progress, 10, paused: true);
        Send(PlaybackEventKind.Progress, 20, paused: true);
        Send(PlaybackEventKind.Progress, 30, paused: true);
        Send(PlaybackEventKind.Progress, 40);
        Send(PlaybackEventKind.Progress, 50);

        Assert.Equal(TimeSpan.FromSeconds(20), Total());
    }

    [Fact]
    public void DeadClient_StopsCountingSixtySecondsAfterTheLastRealReport()
    {
        Send(PlaybackEventKind.Start, 0);
        for (var t = 1; t <= 120; t++)
        {
            Send(PlaybackEventKind.Progress, t, automated: true);
        }

        Assert.Equal(TimeSpan.FromSeconds(60), Total());

        // A real report brings it back: counting resumes from that report
        Send(PlaybackEventKind.Progress, 130);
        Send(PlaybackEventKind.Progress, 131, automated: true);
        Send(PlaybackEventKind.Progress, 132, automated: true);

        Assert.Equal(TimeSpan.FromSeconds(62), Total());
    }

    [Fact]
    public void ConcurrentPlaybacks_EachCount()
    {
        Send(PlaybackEventKind.Start, 0, session: "tv");
        Send(PlaybackEventKind.Start, 0, session: "tablet");
        for (var t = 10; t <= 30; t += 10)
        {
            Send(PlaybackEventKind.Progress, t, session: "tv");
            Send(PlaybackEventKind.Progress, t, session: "tablet");
        }

        Assert.Equal(TimeSpan.FromSeconds(60), Total(_alice));
        Assert.Equal(6, _counted.Count);
        Assert.All(_counted, c => Assert.Equal(TimeSpan.FromSeconds(10), c.To - c.From));
    }

    [Fact]
    public void SameSessionDifferentPlaySessions_AreSeparate()
    {
        Send(PlaybackEventKind.Start, 0, play: "a");
        Send(PlaybackEventKind.Start, 0, play: null);
        Send(PlaybackEventKind.Progress, 10, play: "a");
        Send(PlaybackEventKind.Progress, 10, play: null);

        Assert.Equal(TimeSpan.FromSeconds(20), Total());
    }

    [Fact]
    public void OutOfOrderEvent_AddsNothingAndDoesNotMoveBack()
    {
        Send(PlaybackEventKind.Start, 0);
        Send(PlaybackEventKind.Progress, 20);
        Send(PlaybackEventKind.Progress, 10);
        Send(PlaybackEventKind.Progress, 25);

        Assert.Equal(TimeSpan.FromSeconds(25), Total());
    }

    [Fact]
    public void ProgressForAnUnknownKey_StartsARecordAndAddsNothing()
    {
        Send(PlaybackEventKind.Progress, 0);
        Assert.Empty(_counted);

        Send(PlaybackEventKind.Progress, 10);
        Assert.Equal(TimeSpan.FromSeconds(10), Total());
    }

    [Fact]
    public void Stop_CountsTheLastGapThenRemoves()
    {
        Send(PlaybackEventKind.Start, 0);
        Send(PlaybackEventKind.Stop, 8);
        Send(PlaybackEventKind.Stop, 12);

        Assert.Equal(TimeSpan.FromSeconds(8), Total());
        Assert.Equal(0, _clock.Count);
    }

    [Fact]
    public void Sweep_RemovesIdleRecords()
    {
        Send(PlaybackEventKind.Start, 0, session: "old");
        Send(PlaybackEventKind.Start, 300, session: "recent");

        var removed = _clock.Sweep(_t0.AddMinutes(6));

        Assert.Equal(1, removed);
        Assert.Equal(1, _clock.Count);
        Send(PlaybackEventKind.Progress, 370, session: "old");
        Assert.Empty(_counted);
    }

    [Fact]
    public void Intervals_AreTheCountedWallClockRanges()
    {
        Send(PlaybackEventKind.Start, 0);
        Send(PlaybackEventKind.Progress, 10);

        Assert.Equal([(_alice, _t0, _t0.AddSeconds(10))], _counted);
    }

    private void End(double atSeconds, string session = "s1")
        => _counted.AddRange(_clock.End(session, _t0.AddSeconds(atSeconds)).Select(c => (c.UserId, c.From, c.To)));

    [Fact]
    public void EndedSession_CountsUpToTheEnd_ThenNothingFromAReportThatCrossedTheStop()
    {
        // What the server sends when enforcement stops a playback and the client's report crosses the stop: the
        // plugin's end, Jellyfin's Stop without a PlaySessionId, the late real report, then a minute of the automatic
        // progress it restarts
        Send(PlaybackEventKind.Start, 0);
        Send(PlaybackEventKind.Progress, 5);
        Send(PlaybackEventKind.Progress, 10);
        End(12);
        Send(PlaybackEventKind.Stop, 12, play: null);
        Send(PlaybackEventKind.Progress, 13);
        for (var t = 14; t <= 80; t++)
        {
            Send(PlaybackEventKind.Progress, t, automated: true);
        }

        Assert.Equal(TimeSpan.FromSeconds(12), Total());
        Assert.Equal(0, _clock.Count);
    }

    [Fact]
    public void EndedSession_EndsEachOfItsPlaybacks_AndNoOtherSession()
    {
        Send(PlaybackEventKind.Start, 0, play: "p1");
        Send(PlaybackEventKind.Start, 0, play: "p2");
        Send(PlaybackEventKind.Start, 0, session: "s2");
        End(10);
        Send(PlaybackEventKind.Progress, 20, play: "p1");
        Send(PlaybackEventKind.Progress, 20, play: "p2");
        Send(PlaybackEventKind.Progress, 20, session: "s2");

        Assert.Equal(TimeSpan.FromSeconds(40), Total());
    }

    [Fact]
    public void EndedSession_CountsAgainFromANewStart()
    {
        Send(PlaybackEventKind.Start, 0);
        End(10);
        Send(PlaybackEventKind.Progress, 15);
        Send(PlaybackEventKind.Start, 100, play: "p2");
        Send(PlaybackEventKind.Progress, 110, play: "p2");

        Assert.Equal(TimeSpan.FromSeconds(20), Total());
    }

    [Fact]
    public void EndedSession_IsForgottenOnceTheServerIsQuietForTheIdleTimeout()
    {
        Send(PlaybackEventKind.Start, 0);
        End(10);

        // Still sending (the automatic progress of a session the server shows playing): still ignored
        for (var t = 11; t <= 400; t += 10)
        {
            Send(PlaybackEventKind.Progress, t, automated: true);
        }

        _clock.Sweep(_t0.AddSeconds(400));
        Send(PlaybackEventKind.Progress, 401, automated: true);
        Assert.Equal(TimeSpan.FromSeconds(10), Total());

        // Quiet for six minutes: forgotten, and a later report starts counting like any unknown playback
        _clock.Sweep(_t0.AddSeconds(401).Add(PlaybackClock.IdleTimeout));
        Send(PlaybackEventKind.Progress, 900);
        Send(PlaybackEventKind.Progress, 910);
        Assert.Equal(TimeSpan.FromSeconds(20), Total());
    }

    [Fact]
    public void EndedSession_AClientThatReallyPlaysOnPastTheWindow_CountsAgain()
    {
        // A client that ignores the stop and keeps reporting the same playback, once the kid may play again
        Send(PlaybackEventKind.Start, 0);
        Send(PlaybackEventKind.Progress, 10);
        End(12);
        Send(PlaybackEventKind.Progress, 13);
        Send(PlaybackEventKind.Progress, 14, automated: true);
        Send(PlaybackEventKind.Progress, 21.9);
        Assert.Equal(TimeSpan.FromSeconds(12), Total());

        // The window runs from the end and is not renewed by the reports in it: this one counts like an unknown
        // playback, from the next report on
        Send(PlaybackEventKind.Progress, 22);
        for (var t = 32; t <= 422; t += 10)
        {
            Send(PlaybackEventKind.Progress, t);
        }

        Assert.Equal(TimeSpan.FromSeconds(12 + 400), Total());
    }

    [Fact]
    public void EndedSession_ANewPlaySessionWithoutAStart_Counts()
    {
        Send(PlaybackEventKind.Start, 0, play: "p1");
        End(10);
        Send(PlaybackEventKind.Progress, 12, play: "p2");
        Send(PlaybackEventKind.Progress, 22, play: "p2");
        Send(PlaybackEventKind.Progress, 32, play: "p2");

        Assert.Equal(TimeSpan.FromSeconds(30), Total());
    }

    [Fact]
    public void EndedSession_AutomaticProgressAndStops_NeverCount_EvenPastTheWindow()
    {
        Send(PlaybackEventKind.Start, 0);
        End(10);
        for (var t = 11; t <= 100; t++)
        {
            Send(PlaybackEventKind.Progress, t, automated: true);
        }

        Send(PlaybackEventKind.Stop, 101);
        Send(PlaybackEventKind.Progress, 102, automated: true);

        Assert.Equal(TimeSpan.FromSeconds(10), Total());
        Assert.Equal(0, _clock.Count);
    }

    [Fact]
    public void EndedSession_WithoutPlaybacks_IsMarked_AndAnyLateReportInTheWindowIsDropped()
    {
        Assert.Empty(_clock.End("s1", _t0.AddSeconds(10)));
        Send(PlaybackEventKind.Progress, 11, play: "unknown");
        Send(PlaybackEventKind.Progress, 15, automated: true, play: "unknown");
        Assert.Equal(0, _clock.Count);

        Send(PlaybackEventKind.Progress, 20, play: "unknown");
        Send(PlaybackEventKind.Progress, 30, play: "unknown");
        Assert.Equal(TimeSpan.FromSeconds(10), Total());
    }

    [Fact]
    public void EndedWhilePaused_CountsNothingForThePause()
    {
        Send(PlaybackEventKind.Start, 0);
        Send(PlaybackEventKind.Progress, 10, paused: true);
        End(40);

        Assert.Equal(TimeSpan.FromSeconds(10), Total());
        Assert.Equal(0, _clock.Count);
    }
}
