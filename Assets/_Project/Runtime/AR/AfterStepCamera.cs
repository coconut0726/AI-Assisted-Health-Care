using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using HomeCare.Guidance;
using Meta.XR;
using UnityEngine;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif

namespace HomeCare.AR
{
    public sealed class AfterStepCamera : MonoBehaviour
    {
        [Tooltip("Optional explicit test input for Editor Play Mode. Never used in a headset build.")]
        public Texture2D editorTestImage;
        [Tooltip("Editor only: without a test image, capture what the headset camera renders (the virtual scene). Turn off to use the passthrough camera over Link.")]
        public bool captureViewCameraInEditor = true;
        [Tooltip("Maximum JPEG width. Legacy scenes retain 1280; the Action-flow scene uses 640 for faster polling.")]
        public int maxImageWidth = 1280;
        [Range(20, 100)] public int jpegQuality = 85;
        public bool IsEditorTest { get; private set; }
        PassthroughCameraAccess _access;
        const string CameraPermission = "horizonos.permission.HEADSET_CAMERA";

        public async Task<byte[]> CaptureJpegAsync(CancellationToken cancellation) =>
            (await CaptureFrameAsync(cancellation)).Jpeg;

        /// <summary>
        /// Captures a JPEG together with the camera pose and projection at that moment, so a 2D box
        /// found in the image later can be turned into rays in the room.
        /// </summary>
        public Task<CapturedFrame> CaptureFrameAsync(CancellationToken cancellation) =>
            CaptureFrameAsync(cancellation, null, null, true);

        public Task<CapturedFrame> CaptureFrameAsync(CancellationToken cancellation, int fullImageMaxWidth) =>
            CaptureFrameAsync(cancellation, null, null, true, fullImageMaxWidth);

        // ROI-only callers can skip encoding the full image. Crops always use the original camera texture.
        internal async Task<CapturedFrame> CaptureFrameAsync(CancellationToken cancellation,
            HandTracking hands, HandRoiSettings roiSettings, bool includeFullImage, int fullImageMaxWidth = 0)
        {
            cancellation.ThrowIfCancellationRequested();
            IsEditorTest = false;
#if UNITY_EDITOR
            if (editorTestImage != null)
            {
                IsEditorTest = true;
                return CompleteFrame(editorTestImage, EditorFrame((float)editorTestImage.width / editorTestImage.height,
                    "editor_test_image", false), hands, roiSettings, includeFullImage, fullImageMaxWidth);
            }
            if (captureViewCameraInEditor)
            {
                IsEditorTest = true;
                return RenderView(hands, roiSettings, includeFullImage, fullImageMaxWidth);
            }
#endif
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(CameraPermission))
            {
                bool finished = false;
                var callbacks = new PermissionCallbacks();
                callbacks.PermissionGranted += _ => finished = true;
                callbacks.PermissionDenied += _ => finished = true;
                UnityEngine.Android.Permission.RequestUserPermission(CameraPermission, callbacks);
                float permissionDeadline = Time.realtimeSinceStartup + 60;
                while (!finished && Time.realtimeSinceStartup < permissionDeadline)
                {
                    cancellation.ThrowIfCancellationRequested();
                    await Task.Yield();
                }
                if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(CameraPermission))
                    throw new InvalidOperationException("Headset camera permission was not granted.");
            }
#endif
            if (!PassthroughCameraAccess.IsSupported)
                throw new InvalidOperationException("Passthrough camera is unavailable. Use a supported Quest headset, or assign an explicit Editor test image.");
            if (_access == null)
            {
                var cameraObject = new GameObject("Home Care Camera Access");
                cameraObject.transform.SetParent(transform, false);
                cameraObject.SetActive(false);
                _access = cameraObject.AddComponent<PassthroughCameraAccess>();
                _access.enabled = false;
                _access.CameraPosition = PassthroughCameraAccess.CameraPositionType.Left;
                _access.RequestedResolution = new Vector2Int(1280, 960);
                _access.MaxFramerate = 30;
                _access.enabled = true;
                cameraObject.SetActive(true);
            }
            DateTime previousTimestamp = _access.Timestamp;
            float deadline = Time.realtimeSinceStartup + 15;
            while (Time.realtimeSinceStartup < deadline)
            {
                cancellation.ThrowIfCancellationRequested();
                if (_access.IsPlaying && _access.Timestamp != default && _access.Timestamp != previousTimestamp)
                {
                    var texture = _access.GetTexture();
                    if (texture != null && texture.width > 16 && texture.height > 16)
                    {
                        var pose = _access.GetCameraPose();
                        // Match the SDK's sensor crop, then freeze intrinsics with this frame's pose.
                        var intrinsics = _access.Intrinsics;
                        Vector2 sensor = intrinsics.SensorResolution, resolution = _access.CurrentResolution;
                        Vector2 scale = resolution / sensor;
                        scale /= Mathf.Max(scale.x, scale.y);
                        Vector2 cropSize = sensor * scale, cropOrigin = (sensor - cropSize) * 0.5f;
                        var projection = new CameraFrameProjection(pose, intrinsics.FocalLength / cropSize,
                            (intrinsics.PrincipalPoint - cropOrigin) / cropSize);
                        return CompleteFrame(texture, new CapturedFrame
                        {
                            CameraPose = pose,
                            Projection = projection,
                            ViewportToRay = projection.ViewportToRay,
                            CapturedAtUtc = _access.Timestamp.ToString("o"),
                            Source = "passthrough",
                            MatchesScene = true,
                        }, hands, roiSettings, includeFullImage, fullImageMaxWidth);
                    }
                }
                await Task.Yield();
            }
            throw new TimeoutException("No fresh headset camera frame arrived within 15 seconds.");
        }

#if UNITY_EDITOR
        static Camera EditorCamera()
        {
            var rig = FindAnyObjectByType<OVRCameraRig>();
            return rig != null && rig.centerEyeAnchor != null ? rig.centerEyeAnchor.GetComponent<Camera>() : Camera.main;
        }

        /// <summary>Editor frame: rays come from the head camera with the capture's aspect ratio.</summary>
        static CapturedFrame EditorFrame(float aspect, string source, bool matchesScene)
        {
            var camera = EditorCamera();
            var pose = camera != null ? new Pose(camera.transform.position, camera.transform.rotation) : new Pose(Vector3.zero, Quaternion.identity);
            float tanHalf = Mathf.Tan(0.5f * Mathf.Deg2Rad * (camera != null ? camera.fieldOfView : 60f));
            var projection = new CameraFrameProjection(pose,
                new Vector2(1 / (2 * tanHalf * aspect), 1 / (2 * tanHalf)), Vector2.one * 0.5f);
            return new CapturedFrame
            {
                CameraPose = pose,
                Projection = projection,
                ViewportToRay = projection.ViewportToRay,
                CapturedAtUtc = DateTime.UtcNow.ToString("o"),
                Source = source,
                MatchesScene = matchesScene,
            };
        }

        CapturedFrame RenderView(HandTracking hands, HandRoiSettings settings, bool includeFullImage, int fullImageMaxWidth)
        {
            var camera = EditorCamera();
            if (camera == null) throw new InvalidOperationException("No camera to capture in the Editor.");
            int width = Mathf.Min(1280, Mathf.Max(64, fullImageMaxWidth > 0 ? fullImageMaxWidth : maxImageWidth));
            var target = RenderTexture.GetTemporary(width, width * 3 / 4, 24, RenderTextureFormat.ARGB32);
            var previousTarget = camera.targetTexture;
            var previousColor = camera.backgroundColor;
            var previousMask = camera.cullingMask;
            float previousAspect = camera.aspect;
            try
            {
                camera.targetTexture = target;
                camera.aspect = (float)target.width / target.height;
                camera.backgroundColor = new Color(0.55f, 0.55f, 0.55f, 1); // passthrough stand-in
                // The headset camera never sees our panels, so leave the UI layer out here too.
                int ui = LayerMask.NameToLayer("UI");
                if (ui >= 0) camera.cullingMask &= ~(1 << ui);
                camera.Render();
                return CompleteFrame(target, EditorFrame(camera.aspect, "editor_view", true), hands, settings, includeFullImage, fullImageMaxWidth);
            }
            finally
            {
                camera.targetTexture = previousTarget;
                camera.backgroundColor = previousColor;
                camera.cullingMask = previousMask;
                camera.aspect = previousAspect;
                RenderTexture.ReleaseTemporary(target);
            }
        }
#endif

        CapturedFrame CompleteFrame(Texture source, CapturedFrame frame, HandTracking hands,
            HandRoiSettings settings, bool includeFullImage, int fullImageMaxWidth)
        {
            frame.ImageWidth = source.width; frame.ImageHeight = source.height;
            frame.CapturedAtRealtime = Time.realtimeSinceStartupAsDouble;
            frame.RoiSettings = settings;
            // A static test photo has no relationship to the current tracked hands.
            if (hands != null && settings != null && frame.MatchesScene)
            {
                var crops = new List<HandRoiImage>(2);
                (int, int, int, int)? left = null, right = null;
                foreach (var hand in hands.Hands)
                {
                    if (!hand.IsTracked || (hand.IsSimulated && !settings.allowSimulatedHands)) continue;
                    if (!HandRoiGeometry.TryGetPixelRect(hand.JointPositions, frame.Projection,
                            source.width, source.height, settings, out var rect)) continue;
                    if (settings.JointCrop != null)
                    {
                        var bounds = (rect.xMin, rect.yMin, rect.xMax, rect.yMax);
                        if (hand.Side == HandSide.Left) left = bounds; else right = bounds;
                        continue;
                    }
                    var size = HandRoiGeometry.OutputSize(rect, settings.maxOutputSize);
                    crops.Add(new HandRoiImage
                    {
                        Side = hand.Side, PixelRect = rect, Width = size.x, Height = size.y,
                        IsSimulated = hand.IsSimulated, JointSampledAtRealtime = hand.SampledAtRealtime,
                        Jpeg = EncodeRegion(source, rect, size.x, size.y, settings.jpegQuality),
                    });
                }
                if (settings.JointCrop != null)
                {
                    var bounds = settings.JointCrop.Next(source.width, source.height, left, right);
                    if (bounds.HasValue)
                    {
                        var b = bounds.Value;
                        var rect = new RectInt(b.left, b.bottom, b.right - b.left, b.top - b.bottom);
                        var size = HandRoiGeometry.OutputSize(rect, settings.maxOutputSize);
                        frame.VisibleHands = left.HasValue && right.HasValue ? "both" : left.HasValue ? "left" : "right";
                        frame.JointHandJpeg = EncodeRegion(source, rect, size.x, size.y, settings.jpegQuality);
                    }
                }
                frame.HandRois = crops.ToArray();
            }
            if (includeFullImage) frame.Jpeg = Encode(source, fullImageMaxWidth);
            return frame;
        }

        byte[] Encode(Texture source, int fullImageMaxWidth)
        {
            int width = Mathf.Min(source.width, Mathf.Max(64, fullImageMaxWidth > 0 ? fullImageMaxWidth : maxImageWidth));
            int height = Mathf.Max(1, Mathf.RoundToInt((float)source.height * width / source.width));
            return EncodeRegion(source, new RectInt(0, 0, source.width, source.height), width, height, jpegQuality);
        }

        /// <summary>Crop original texture pixels (bottom-left origin) and encode at the requested output size.</summary>
        public static byte[] EncodeRegion(Texture source, RectInt rect, int width, int height, int quality)
        {
            var temporary = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            var previous = RenderTexture.active;
            Texture2D readable = null;
            try
            {
                Graphics.Blit(source, temporary, new Vector2((float)rect.width / source.width, (float)rect.height / source.height),
                    new Vector2((float)rect.x / source.width, (float)rect.y / source.height));
                RenderTexture.active = temporary;
                readable = new Texture2D(width, height, TextureFormat.RGB24, false);
                readable.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                readable.Apply();
                return readable.EncodeToJPG(Mathf.Clamp(quality, 20, 100));
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(temporary);
                if (readable != null)
                {
#if UNITY_EDITOR
                    if (!Application.isPlaying) DestroyImmediate(readable); else Destroy(readable);
#else
                    Destroy(readable);
#endif
                }
            }
        }
    }

    /// <summary>A camera image plus what is needed to map image points back into the room.</summary>
    public sealed class CapturedFrame
    {
        /// <summary>Full image; null only for an explicit ROI-only capture.</summary>
        public byte[] Jpeg;
        public int ImageWidth, ImageHeight;
        public string CapturedAtUtc;
        public double CapturedAtRealtime;
        public CameraFrameProjection Projection;
        public HandRoiSettings RoiSettings;
        public byte[] JointHandJpeg;
        public string VisibleHands;
        public HandRoiImage[] HandRois = Array.Empty<HandRoiImage>();
        /// <summary>World pose of the camera when the image was taken.</summary>
        public Pose CameraPose;
        /// <summary>Viewport point (0,0 bottom-left to 1,1 top-right of the image) to a world ray, using the capture-time pose.</summary>
        public Func<Vector2, Ray> ViewportToRay;
        /// <summary>passthrough | editor_view | editor_test_image</summary>
        public string Source;
        /// <summary>False when the image does not show the current scene (an Editor test photo), so depth cannot be measured.</summary>
        public bool MatchesScene;
    }

    public sealed class HandRoiImage
    {
        public HandSide Side;
        /// <summary>Crop bounds in ORIGINAL image pixels, bottom-left origin.</summary>
        public RectInt PixelRect;
        public int Width, Height;
        public bool IsSimulated;
        public double JointSampledAtRealtime;
        public byte[] Jpeg;
    }
}
