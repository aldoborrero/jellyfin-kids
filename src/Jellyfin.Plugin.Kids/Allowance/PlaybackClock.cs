using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Kids.Enforcement;

namespace Jellyfin.Plugin.Kids.Allowance;

/// <summary>
/// Turns playback events into playing time (research R2): wall-clock time between two events of the same playback,
/// only while it was playing, at most <see cref="MaxGap"/> per gap, and no later than <see cref="RealReportCutOff"/>
/// after the client's last real report.
/// </summary>
/// <remarks>Not thread-safe: the caller serialises calls.</remarks>
public sealed class PlaybackClock
{
    /// <summary>The most time counted from one gap between events.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);

    /// <summary>How long synthesised progress keeps counting after the client's last real report.</summary>
    public static readonly TimeSpan RealReportCutOff = TimeSpan.FromSeconds(60);

    /// <summary>How long a playback with no event is kept before the sweep removes it.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(6);

    /// <summary>
    /// How long after the plugin ends a playback a real report of it is still taken as one that crossed the stop: the
    /// enforcer's repeat interval, so a client that plays on while denied is stopped again before it counts more.
    /// </summary>
    public static readonly TimeSpan LateReportWindow = PlaybackEnforcer.RepeatInterval;

    private readonly Dictionary<(string SessionId, string PlaySessionId), Record> _records = [];

    // Sessions whose playback the plugin ended: see End
    private readonly Dictionary<string, Ended> _ended = [];

    /// <summary>
    /// Gets how many playbacks are being followed.
    /// </summary>
    public int Count => _records.Count;

    /// <summary>
    /// Applies an event.
    /// </summary>
    /// <param name="playbackEvent">The event.</param>
    /// <returns>The wall-clock intervals to count, with the user to count them for.</returns>
    public IReadOnlyList<(Guid UserId, DateTimeOffset From, DateTimeOffset To)> Apply(PlaybackEvent playbackEvent)
    {
        ArgumentNullException.ThrowIfNull(playbackEvent);
        var playSessionId = playbackEvent.PlaySessionId ?? string.Empty;
        var key = (playbackEvent.SessionId, playSessionId);
        var at = playbackEvent.At;
        if (_ended.TryGetValue(playbackEvent.SessionId, out var ended))
        {
            if (ended.Ignores(playbackEvent, playSessionId))
            {
                ended.LastEventAt = at;
                return [];
            }

            // A new start, or a client that really plays on: counted again, as any playback
            _ended.Remove(playbackEvent.SessionId);
        }

        if (!_records.TryGetValue(key, out var record))
        {
            // A start, or a playback that began before the plugin or before the user became a kid: count from now
            if (playbackEvent.Kind != PlaybackEventKind.Stop)
            {
                _records[key] = new Record(playbackEvent.OwnerUserId, at, at, !playbackEvent.IsPaused);
            }

            return [];
        }

        if (playbackEvent.Kind == PlaybackEventKind.Stop)
        {
            _records.Remove(key);
        }

        // Out of order: the time up to LastEventAt is already counted
        if (at < record.LastEventAt)
        {
            return [];
        }

        IReadOnlyList<(Guid, DateTimeOffset, DateTimeOffset)> counted = [];
        var end = at < record.LastRealAt + RealReportCutOff ? at : record.LastRealAt + RealReportCutOff;
        if (record.Playing && end > record.LastEventAt)
        {
            var to = end - record.LastEventAt > MaxGap ? record.LastEventAt + MaxGap : end;
            counted = [(record.OwnerUserId, record.LastEventAt, to)];
        }

        record.Playing = !playbackEvent.IsPaused;
        record.LastEventAt = at;
        if (!playbackEvent.IsAutomated)
        {
            record.LastRealAt = at;
        }

        return counted;
    }

    /// <summary>
    /// Ends every playback of a session the plugin stopped: each counts up to <paramref name="at"/>, as with a stop. Then
    /// the session is marked until a new start: its automatic progress and stops are not counted, and neither are real
    /// reports of the ended playbacks within <see cref="LateReportWindow"/> of the end.
    /// </summary>
    /// <remarks>
    /// A client report that crosses the stop makes the server show the session playing again, and restarts its
    /// automatic progress until its idle check, up to 10 minutes later. None of that is watching. A real report after
    /// the window, or of another playback, is a client that plays on: it clears the mark and counts like an unknown
    /// playback, from the next report.
    /// </remarks>
    /// <param name="sessionId">The session.</param>
    /// <param name="at">When its playback was ended.</param>
    /// <returns>The wall-clock intervals to count, with the play session and the user to count them for.</returns>
    public IReadOnlyList<(string PlaySessionId, Guid UserId, DateTimeOffset From, DateTimeOffset To)> End(string sessionId, DateTimeOffset at)
    {
        // Ended again while marked (a repeated stop): the playbacks ended before stay ended
        var playSessionIds = _ended.Remove(sessionId, out var earlier) ? earlier.PlaySessionIds : [];
        List<(string PlaySessionId, Guid UserId, DateTimeOffset From, DateTimeOffset To)> counted = [];
        foreach (var (key, record) in _records.Where(r => r.Key.SessionId == sessionId).ToList())
        {
            var stop = new PlaybackEvent(PlaybackEventKind.Stop, sessionId, key.PlaySessionId, record.OwnerUserId, false, false, at);
            counted.AddRange(Apply(stop).Select(c => (key.PlaySessionId, c.UserId, c.From, c.To)));
            playSessionIds.Add(key.PlaySessionId);
        }

        _ended[sessionId] = new Ended(at, playSessionIds);
        return counted;
    }

    /// <summary>
    /// Removes the playbacks with no event for <see cref="IdleTimeout"/>, and forgets ended sessions just as idle.
    /// </summary>
    /// <param name="now">The current time.</param>
    /// <returns>How many playbacks were removed.</returns>
    public int Sweep(DateTimeOffset now)
    {
        var idle = _records.Where(r => now - r.Value.LastEventAt >= IdleTimeout).Select(r => r.Key).ToList();
        foreach (var key in idle)
        {
            _records.Remove(key);
        }

        foreach (var sessionId in _ended.Where(e => now - e.Value.LastEventAt >= IdleTimeout).Select(e => e.Key).ToList())
        {
            _ended.Remove(sessionId);
        }

        return idle.Count;
    }

    private sealed class Ended(DateTimeOffset at, HashSet<string> playSessionIds)
    {
        // When the playback was ended: the window for late reports runs from here and is never renewed
        public DateTimeOffset At { get; } = at;

        // The last event, for the sweep
        public DateTimeOffset LastEventAt { get; set; } = at;

        // The playbacks it ended; none known, then any real report within the window is taken as a late one
        public HashSet<string> PlaySessionIds { get; } = playSessionIds;

        public bool Ignores(PlaybackEvent playbackEvent, string playSessionId) => playbackEvent.Kind switch
        {
            PlaybackEventKind.Start => false,
            PlaybackEventKind.Stop => true,
            _ => playbackEvent.IsAutomated
                || (playbackEvent.At - At < LateReportWindow && (PlaySessionIds.Count == 0 || PlaySessionIds.Contains(playSessionId))),
        };
    }

    private sealed class Record(Guid ownerUserId, DateTimeOffset lastEventAt, DateTimeOffset lastRealAt, bool playing)
    {
        public Guid OwnerUserId { get; } = ownerUserId;

        public DateTimeOffset LastEventAt { get; set; } = lastEventAt;

        public DateTimeOffset LastRealAt { get; set; } = lastRealAt;

        public bool Playing { get; set; } = playing;
    }
}
