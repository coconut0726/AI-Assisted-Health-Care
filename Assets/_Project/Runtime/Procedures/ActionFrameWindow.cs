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
    }

    /// <summary>Bounded, in-memory frames for one Action attempt/observation epoch.</summary>
    public sealed class ActionFrameWindow
    {
        public const double DurationSeconds = 5;
        public string ScopeId { get; private set; }
        public int Count => _frames.Count;
        public double SpanSeconds => Count < 2 ? 0 : _frames[Count - 1].CapturedAtRealtime - _frames[0].CapturedAtRealtime;
        readonly List<ActionObservationFrame> _frames = new();

        public void Reset(string scopeId) { _frames.Clear(); ScopeId = scopeId; }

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
            _frames.RemoveAll(f => f.CapturedAtRealtime < newest - DurationSeconds);
            if (Count > 64) _frames.RemoveRange(0, Count - 64);
            return true;
        }

        public ActionObservationFrame[] Snapshot(double now, int maxFrames = 6)
        {
            if (double.IsNaN(now) || double.IsInfinity(now) || maxFrames < 2) throw new ArgumentOutOfRangeException();
            var frames = _frames.Where(f => f.CapturedAtRealtime >= now - DurationSeconds && f.CapturedAtRealtime <= now).ToArray();
            if (frames.Length <= maxFrames) return frames;
            return Enumerable.Range(0, maxFrames).Select(i => frames[(int)Math.Round((double)i * (frames.Length - 1) / (maxFrames - 1))]).ToArray();
        }
    }
}
