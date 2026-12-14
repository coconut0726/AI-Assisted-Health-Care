using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeCare.Procedures.Actions
{
    public sealed class ActionObservationFrame
    {
        public string FrameId, ScopeId, CapturedAtUtc;
        public double CapturedAtRealtime;
        public byte[] Jpeg;
        // Present only for an encoded joint hand crop, never for a scene image.
        public string VisibleHands;
    }

    /// <summary>Bounded, in-memory frames for one Action attempt/observation epoch.</summary>
    public sealed class ActionFrameWindow
    {
        public const double DurationSeconds = 5;
        public string ScopeId { get; private set; }
        public double LastEvictedTime { get; private set; } = double.NegativeInfinity;
        public int Count => _frames.Count;
        public double SpanSeconds => Count < 2 ? 0 : _frames[Count - 1].CapturedAtRealtime - _frames[0].CapturedAtRealtime;
        readonly List<ActionObservationFrame> _frames = new();

        public void Reset(string scopeId) { _frames.Clear(); ScopeId = scopeId; LastEvictedTime = double.NegativeInfinity; }

        public bool Add(ActionObservationFrame frame)
        {
            if (frame == null || ScopeId == null || frame.ScopeId != ScopeId) return false;
            if (string.IsNullOrEmpty(frame.FrameId) || string.IsNullOrWhiteSpace(frame.CapturedAtUtc) ||
                frame.Jpeg == null || frame.Jpeg.Length == 0 || double.IsNaN(frame.CapturedAtRealtime) || double.IsInfinity(frame.CapturedAtRealtime))
                throw new ArgumentException("A timestamped JPEG and frame ID are required.");
            if (_frames.Any(f => f.FrameId == frame.FrameId)) return false;
            double newest = Count == 0 ? frame.CapturedAtRealtime : Math.Max(frame.CapturedAtRealtime, _frames[Count - 1].CapturedAtRealtime);
            if (frame.CapturedAtRealtime < newest - DurationSeconds) return false;
            _frames.Add(frame); _frames.Sort((a, b) => a.CapturedAtRealtime.CompareTo(b.CapturedAtRealtime));
            while (Count > 64 || _frames[0].CapturedAtRealtime < newest - DurationSeconds)
            {
                LastEvictedTime = _frames[0].CapturedAtRealtime;
                _frames.RemoveAt(0);
            }
            return true;
        }

        public ActionObservationFrame[] Snapshot(double now, int maxFrames = 6, double observeFrom = double.NegativeInfinity)
        {
            if (double.IsNaN(now) || double.IsInfinity(now) || maxFrames < 2) throw new ArgumentOutOfRangeException();
            var frames = _frames.Where(f => f.CapturedAtRealtime >= Math.Max(observeFrom, now - DurationSeconds) && f.CapturedAtRealtime <= now).ToArray();
            return Uniform(frames, maxFrames);
        }

        // Use the last successfully returned window as the exclusive cursor. Failed requests can retry.
        public double? LatestAtOrBefore(double time) =>
            _frames.LastOrDefault(f => f.CapturedAtRealtime <= time)?.CapturedAtRealtime;

        public ActionObservationFrame[] Unchecked(double now, double through, out bool expired, double end = double.PositiveInfinity)
        {
            expired = LastEvictedTime > through || _frames.Any(f => f.CapturedAtRealtime > through &&
                f.CapturedAtRealtime <= end && f.CapturedAtRealtime < now - DurationSeconds);
            var candidates = _frames.Where(f => f.CapturedAtRealtime > through &&
                f.CapturedAtRealtime >= now - DurationSeconds && f.CapturedAtRealtime <= Math.Min(now, end)).ToArray();
            return Uniform(candidates, 4);
        }

        static ActionObservationFrame[] Uniform(ActionObservationFrame[] frames, int maxFrames)
        {
            if (frames.Length <= maxFrames) return frames;
            return Enumerable.Range(0, maxFrames).Select(i => frames[(int)Math.Round((double)i * (frames.Length - 1) / (maxFrames - 1))]).ToArray();
        }
    }
}
