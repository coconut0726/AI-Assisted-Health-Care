using System;
using HomeCare.AR;
using UnityEngine;

namespace AHC.VR.EditorTools
{
    public static class HandRoiChecks
    {
        public static void RunBatch()
        {
            int count = Run();
            Debug.Log($"Hand ROI: {count} projection, clipping and output-size checks passed.");
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Debug.Log("Hand ROI: GPU crop checks skipped (no graphics device).");
            else { RunGraphics(); Debug.Log("Hand ROI: GPU crop orientation, colour and JPEG dimensions passed."); }
        }

        public static int Run()
        {
            int count = 0;
            var projection = new CameraFrameProjection(Pose.identity, Vector2.one, Vector2.one * 0.5f);
            var settings = new HandRoiSettings { paddingFraction = 0.5f, minimumPaddingPixels = 0, minimumCropPixels = 1, square = false };
            var joints = new[] { new Vector3(-0.125f, -0.125f, 1), new Vector3(0.125f, 0.125f, 1) };
            Check(HandRoiGeometry.TryGetPixelRect(joints, projection, 640, 480, settings, out var rect) &&
                rect == new RectInt(160, 120, 320, 240), "Padding is based on native camera pixels", ref count);
            settings.square = true;
            Check(HandRoiGeometry.TryGetPixelRect(joints, projection, 640, 480, settings, out rect) &&
                rect == new RectInt(160, 80, 320, 320), "Square bounds expand around the same centre", ref count);
            settings.square = false; settings.paddingFraction = 0;
            Check(HandRoiGeometry.TryGetPixelRect(new[] { new Vector3(-0.6f, 0, 1), new Vector3(-0.4f, 0.1f, 1) },
                projection, 640, 480, settings, out rect) && rect.x == 0 && rect.xMax <= 640,
                "Partially visible hands are clipped at the image edge", ref count);
            Check(!HandRoiGeometry.TryGetPixelRect(new[] { new Vector3(2, 0, 1) }, projection, 640, 480, settings, out _),
                "Offscreen hands do not produce unrelated border crops", ref count);
            Check(!HandRoiGeometry.TryGetPixelRect(new[] { new Vector3(0, 0, -1), Vector3.zero }, projection, 640, 480, settings, out _),
                "Behind-camera and near-plane joints are ignored", ref count);
            Check(!HandRoiGeometry.TryGetPixelRect(new[] { new Vector3(float.NaN, 0, 1), new Vector3(float.PositiveInfinity, 0, 1) },
                projection, 640, 480, settings, out _), "Invalid tracking coordinates cannot create a crop", ref count);
            Check(!HandRoiGeometry.TryGetPixelRect(Array.Empty<Vector3>(), projection, 640, 480, settings, out _),
                "Lost tracking has no ROI", ref count);
            settings.minimumCropPixels = 96;
            Check(HandRoiGeometry.TryGetPixelRect(new[] { new Vector3(0, 0, 1) }, projection, 640, 480, settings, out rect) &&
                rect == new RectInt(272, 192, 96, 96), "Small or simulated hands retain a minimum crop size", ref count);
            Check(HandRoiGeometry.OutputSize(new RectInt(0, 0, 1200, 600), 384) == new Vector2Int(384, 192),
                "Output cap preserves aspect ratio", ref count);
            Check(HandRoiGeometry.OutputSize(new RectInt(0, 0, 64, 96), 384) == new Vector2Int(64, 96),
                "Small native crops are not enlarged", ref count);
            settings.paddingFraction = 2;
            Check(HandRoiGeometry.TryGetPixelRect(joints, projection, 640, 480, settings, out rect) &&
                rect.x >= 0 && rect.y >= 0 && rect.xMax <= 640 && rect.yMax <= 480,
                "Large context margins stay within the image", ref count);
            var pose = new Pose(new Vector3(2, 1, -3), Quaternion.Euler(10, 60, 5));
            var shifted = new CameraFrameProjection(pose, new Vector2(0.8f, 1.1f), new Vector2(0.43f, 0.56f));
            var viewport = new Vector2(0.21f, 0.74f);
            var ray = shifted.ViewportToRay(viewport);
            var roundTrip = shifted.WorldToViewport(ray.GetPoint(1.7f));
            Check(Vector2.Distance(viewport, new Vector2(roundTrip.x, roundTrip.y)) < 0.0001f,
                "Frozen pose and off-centre intrinsics round-trip", ref count);
            Check(!HandRoiGeometry.TryGetPixelRect(joints, projection, 0, 480, settings, out _),
                "Invalid image dimensions are rejected", ref count);
            return count;
        }

        static void RunGraphics()
        {
            var source = new Texture2D(64, 64, TextureFormat.RGB24, false);
            var decoded = new Texture2D(2, 2);
            try
            {
                var pixels = new Color[64 * 64];
                for (int y = 0; y < 64; y++)
                    for (int x = 0; x < 64; x++)
                        pixels[y * 64 + x] = y < 32 ? (x < 32 ? Color.red : Color.green) : (x < 32 ? Color.blue : Color.yellow);
                source.SetPixels(pixels); source.Apply();
                var regions = new[] { new RectInt(0, 0, 32, 32), new RectInt(32, 0, 32, 32), new RectInt(0, 32, 32, 32) };
                var expected = new[] { Color.red, Color.green, Color.blue };
                for (int i = 0; i < regions.Length; i++)
                {
                    byte[] jpeg = AfterStepCamera.EncodeRegion(source, regions[i], 16, 16, 100);
                    if (!decoded.LoadImage(jpeg) || decoded.width != 16 || decoded.height != 16)
                        throw new Exception("ROI JPEG dimensions differ from the requested crop.");
                    var colour = decoded.GetPixel(8, 8);
                    if (Mathf.Abs(colour.r - expected[i].r) > 0.1f || Mathf.Abs(colour.g - expected[i].g) > 0.1f || Mathf.Abs(colour.b - expected[i].b) > 0.1f)
                        throw new Exception("GPU crop selected the wrong source quadrant (orientation/offset mismatch).");
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(source); UnityEngine.Object.DestroyImmediate(decoded); }
        }

        static void Check(bool value, string message, ref int count)
        { if (!value) throw new Exception("Hand ROI: " + message); count++; }
    }
}
