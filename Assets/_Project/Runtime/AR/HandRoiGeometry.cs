using System;
using System.Collections.Generic;
using UnityEngine;

namespace HomeCare.AR
{
    [Serializable]
    public sealed class HandRoiSettings
    {
        [Tooltip("Extra space on EACH side, as a fraction of the hand's projected width/height. 0.5 doubles each dimension before clipping.")]
        [Range(0, 2)] public float paddingFraction = 0.5f;
        [Tooltip("Minimum border in original camera pixels, including the thickness around joint centres.")]
        [Min(0)] public int minimumPaddingPixels = 16;
        [Min(1)] public int minimumCropPixels = 96;
        [Tooltip("Maximum output side length. Crops are never enlarged; their aspect ratio is preserved.")]
        [Min(32)] public int maxOutputSize = 384;
        [Range(20, 100)] public int jpegQuality = 80;
        public bool square = true;
        [Tooltip("Allow the Editor mouse stand-in to make a crop. Keep off for real hand measurements.")]
        public bool allowSimulatedHands;

        [NonSerialized] internal JointHandCrop JointCrop;
        public HandRoiSettings Snapshot() => (HandRoiSettings)MemberwiseClone();
    }

    /// <summary>Pinhole projection frozen at capture time. Coordinates follow the camera texture: bottom-left origin.</summary>
    public sealed class CameraFrameProjection
    {
        public readonly Pose Pose;
        public readonly Vector2 FocalLength, PrincipalPoint;

        public CameraFrameProjection(Pose pose, Vector2 focalLength, Vector2 principalPoint)
        { Pose = pose; FocalLength = focalLength; PrincipalPoint = principalPoint; }

        public Vector3 WorldToViewport(Vector3 point)
        {
            var local = Quaternion.Inverse(Pose.rotation) * (point - Pose.position);
            if (local.z <= 0.01f) return new Vector3(0, 0, -1);
            return new Vector3(local.x / local.z * FocalLength.x + PrincipalPoint.x,
                local.y / local.z * FocalLength.y + PrincipalPoint.y, local.z);
        }

        public Ray ViewportToRay(Vector2 point) => new(Pose.position, Pose.rotation * new Vector3(
            (point.x - PrincipalPoint.x) / FocalLength.x,
            (point.y - PrincipalPoint.y) / FocalLength.y, 1).normalized);
    }

    public static class HandRoiGeometry
    {
        /// <summary>Projects joints, expands for hand thickness/context, rounds outward and clips to the original image.</summary>
        public static bool TryGetPixelRect(IReadOnlyList<Vector3> worldJoints, CameraFrameProjection projection,
            int width, int height, HandRoiSettings settings, out RectInt rect)
        {
            rect = default;
            if (worldJoints == null || projection == null || settings == null || width < 1 || height < 1) return false;
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
            int valid = 0;
            foreach (var joint in worldJoints)
            {
                var v = projection.WorldToViewport(joint);
                if (v.z <= 0 || !Finite(v.x) || !Finite(v.y) || !Finite(v.z)) continue;
                minX = Mathf.Min(minX, v.x * width); maxX = Mathf.Max(maxX, v.x * width);
                minY = Mathf.Min(minY, v.y * height); maxY = Mathf.Max(maxY, v.y * height);
                valid++;
            }
            if (valid == 0 || maxX < 0 || maxY < 0 || minX >= width || minY >= height) return false;
            float padding = Finite(settings.paddingFraction) ? Mathf.Clamp(settings.paddingFraction, 0, 2) : 0.5f;
            float border = Mathf.Max(0, settings.minimumPaddingPixels);
            float w = Mathf.Max(Mathf.Max(1, settings.minimumCropPixels), maxX - minX + 2 * Mathf.Max(border, (maxX - minX) * padding));
            float h = Mathf.Max(Mathf.Max(1, settings.minimumCropPixels), maxY - minY + 2 * Mathf.Max(border, (maxY - minY) * padding));
            if (settings.square) w = h = Mathf.Max(w, h);
            float cx = (minX + maxX) * 0.5f, cy = (minY + maxY) * 0.5f;
            int x0 = Mathf.FloorToInt(Mathf.Clamp(cx - w * 0.5f, 0, width));
            int y0 = Mathf.FloorToInt(Mathf.Clamp(cy - h * 0.5f, 0, height));
            int x1 = Mathf.CeilToInt(Mathf.Clamp(cx + w * 0.5f, 0, width));
            int y1 = Mathf.CeilToInt(Mathf.Clamp(cy + h * 0.5f, 0, height));
            rect = new RectInt(x0, y0, x1 - x0, y1 - y0);
            return rect.width > 0 && rect.height > 0;
        }

        public static Vector2Int OutputSize(RectInt rect, int maxSide)
        {
            float scale = Mathf.Min(1, Mathf.Max(32, maxSide) / (float)Mathf.Max(1, Mathf.Max(rect.width, rect.height)));
            return new Vector2Int(Mathf.Max(1, Mathf.RoundToInt(rect.width * scale)), Mathf.Max(1, Mathf.RoundToInt(rect.height * scale)));
        }

        static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
