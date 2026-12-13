using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HomeCare.Guidance;
using Newtonsoft.Json;
using UnityEngine;

namespace HomeCare.AR
{
    /// <summary>Produces hand crops alongside verification, or independently for an ROI-only consumer.</summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(AfterStepCamera), typeof(HandTracking))]
    public sealed class HandRoiCapture : MonoBehaviour
    {
        public HandRoiSettings settings = new();
        [Tooltip("Independent camera sampling for preview/future HOI input. Does not call the VLM or advance Actions.")]
        public bool captureContinuously;
        [Min(0.1f)] public float captureInterval = 0.2f;
        [Tooltip("Keep a full image for the preview/save tools. Turn off for ROI-only sampling.")]
        public bool includeFullImageInPreview = true;
        public CapturedFrame LastFrame { get; private set; }
        public string LastError { get; private set; }
        public bool IsCapturing { get; private set; }
        CancellationTokenSource _lifetime;
        double _nextCaptureAt;

        void OnEnable() { _lifetime = new CancellationTokenSource(); _nextCaptureAt = 0; }
        void OnDisable() { _lifetime?.Cancel(); _lifetime?.Dispose(); _lifetime = null; LastFrame = null; }

        void Update()
        {
            if (!captureContinuously || IsCapturing || Time.realtimeSinceStartupAsDouble < _nextCaptureAt) return;
            float interval = float.IsNaN(captureInterval) || float.IsInfinity(captureInterval) ? 0.2f : Mathf.Max(0.1f, captureInterval);
            _nextCaptureAt = Time.realtimeSinceStartupAsDouble + interval;
            CaptureNow();
        }

        /// <summary>Serializes camera requests. A future HOI caller can set includeFullImage=false to encode only the crops.</summary>
        public async Task<CapturedFrame> CaptureAsync(CancellationToken cancellation, bool includeFullImage = true,
            int fullImageMaxWidth = 0, bool includeHandRois = true, JointHandCrop jointCrop = null)
        {
            if (!isActiveAndEnabled || _lifetime == null) throw new InvalidOperationException("Hand ROI capture is disabled.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime.Token, destroyCancellationToken);
            while (IsCapturing) { linked.Token.ThrowIfCancellationRequested(); await Task.Yield(); }
            linked.Token.ThrowIfCancellationRequested();
            IsCapturing = true;
            try
            {
                var options = includeHandRois ? (settings ?? new HandRoiSettings()).Snapshot() : null;
                if (options != null) options.JointCrop = jointCrop;
                var frame = await GetComponent<AfterStepCamera>().CaptureFrameAsync(linked.Token,
                    includeHandRois ? GetComponent<HandTracking>() : null,
                    options, includeFullImage, fullImageMaxWidth);
                linked.Token.ThrowIfCancellationRequested();
                if (includeHandRois && jointCrop == null) { LastFrame = frame; LastError = null; }
                return frame;
            }
            finally { IsCapturing = false; }
        }

        [ContextMenu("Capture hand ROI now (Play Mode)")]
        public async void CaptureNow()
        {
            if (!Application.isPlaying || !isActiveAndEnabled || IsCapturing) return;
            try { await CaptureAsync(CancellationToken.None, includeFullImageInPreview); }
            catch (OperationCanceledException) { }
            catch (Exception e) { LastFrame = null; LastError = e.Message; Debug.LogWarning("[Hand ROI] " + e.Message, this); }
        }

        /// <summary>Explicit debug export only; continuous capture never writes images to disk.</summary>
        public string SaveLatest()
        {
            var frame = LastFrame ?? throw new InvalidOperationException("Capture a frame first.");
            string directory = Path.Combine(Application.persistentDataPath, "HandRoiCaptures",
                DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(directory);
            if (frame.Jpeg != null) File.WriteAllBytes(Path.Combine(directory, "full.jpg"), frame.Jpeg);
            foreach (var crop in frame.HandRois)
                File.WriteAllBytes(Path.Combine(directory, crop.Side.ToString().ToLowerInvariant() + ".jpg"), crop.Jpeg);
            File.WriteAllText(Path.Combine(directory, "capture.json"), JsonConvert.SerializeObject(new
            {
                captured_at_utc = frame.CapturedAtUtc, source = frame.Source,
                image_width = frame.ImageWidth, image_height = frame.ImageHeight,
                coordinate_origin = "top_left", settings = frame.RoiSettings,
                rois = frame.HandRois.Select(c => new
                {
                    hand = c.Side.ToString().ToLowerInvariant(), is_simulated = c.IsSimulated,
                    pixel_rect = new { x = c.PixelRect.x, y = frame.ImageHeight - c.PixelRect.yMax, width = c.PixelRect.width, height = c.PixelRect.height },
                    output_width = c.Width, output_height = c.Height,
                    joint_sample_age_seconds = Math.Max(0, frame.CapturedAtRealtime - c.JointSampledAtRealtime),
                }).ToArray(),
            }, Formatting.Indented));
            Debug.Log("[Hand ROI] Saved " + directory, this);
            return directory;
        }
    }
}
