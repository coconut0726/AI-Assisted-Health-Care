using System;
using HomeCare.AR;
using HomeCare.Authoring;
using HomeCare.Guidance;
using UnityEngine;

namespace AHC.VR.EditorTools
{
    public static class ActionSupplySpatialChecks
    {
        [UnityEditor.MenuItem("AHC/Checks/Action supply mapping")]
        public static void RunBatch()
        {
            int policy = ActionFlowChecks.Run("Assets/_Project/Content/Procedures");
            int count = 0;
            Action<bool, string> check = (ok, message) => { if (!ok) throw new Exception("Supply mapping: " + message); count++; };
            var detection = new DetectedObject { found = true, box_2d = new[] { 100, 200, 300, 600 } };
            Rect rect = detection.ViewportRect;
            check(Near(rect.xMin, 0.2f) && Near(rect.xMax, 0.6f), "x coordinates use indices 1 and 3");
            check(Near(rect.yMin, 0.7f) && Near(rect.yMax, 0.9f), "top-left image coordinates flip to the Unity viewport");
            var capturedPose = new Pose(new Vector3(1, 2, 3), Quaternion.Euler(0, 90, 0));
            var frame = new CapturedFrame { CameraPose = capturedPose, MatchesScene = false, Source = "editor_test_image",
                ViewportToRay = v => new Ray(capturedPose.position,
                    capturedPose.rotation * new Vector3((v.x - 0.5f) * 2, (v.y - 0.5f) * 2, 1).normalized) };
            var geometry = SpatialLifter.Capture(frame, null, 2, 2, 0.6f);
            var world = geometry.Lift(rect);
            var ray = frame.ViewportToRay(rect.center);
            check(Vector3.Distance(world.FrontCenter, ray.GetPoint(0.6f)) < 0.0001f, "box uses capture-time camera pose and ray");
            check(world.depthSource == "default_distance" && geometry.DepthSamples == 0,
                "unavailable depth remains explicitly approximate");
            check(world.size.x > 0 && world.size.y > 0 && world.size.z > 0, "mapped marker has positive dimensions");
            var repeated = geometry.Lift(rect);
            check(Vector3.Distance(repeated.FrontCenter, world.FrontCenter) < 0.0001f, "frozen geometry is stable while inference completes");
            Debug.Log($"Action supplies: {policy} policy checks and {count} spatial mapping checks passed.");
        }

        static bool Near(float a, float b) => Mathf.Abs(a - b) < 0.0001f;
    }
}
