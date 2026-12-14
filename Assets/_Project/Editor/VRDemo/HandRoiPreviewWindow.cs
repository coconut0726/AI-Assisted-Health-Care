using HomeCare.AR;
using UnityEditor;
using UnityEngine;

namespace AHC.VR.EditorTools
{
    public sealed class HandRoiPreviewWindow : EditorWindow
    {
        HandRoiCapture _capture;
        CapturedFrame _shownFrame;
        Texture2D _full, _left, _right;
        Vector2 _scroll;
        string _saveError;

        [MenuItem("AHC/Hand ROI Preview")]
        public static void Open() => GetWindow<HandRoiPreviewWindow>("Hand ROI");
        void OnInspectorUpdate() => Repaint();
        void OnDisable() => ClearTextures();

        void OnGUI()
        {
            if (!EditorApplication.isPlaying)
            { EditorGUILayout.HelpBox("Play the V3 demo to preview hand crops. Verification uses the full image; these crops are separate HOI inputs.", MessageType.Info); return; }
            if (_capture == null) _capture = FindAnyObjectByType<HandRoiCapture>();
            if (_capture == null)
            { EditorGUILayout.HelpBox("No HandRoiCapture found. Open the V3 demo, or add HandRoiCapture to an object with AfterStepCamera.", MessageType.Info); return; }
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            var serialized = new SerializedObject(_capture);
            serialized.Update();
            EditorGUILayout.PropertyField(serialized.FindProperty("settings"), true);
            EditorGUILayout.PropertyField(serialized.FindProperty("captureContinuously"));
            EditorGUILayout.PropertyField(serialized.FindProperty("captureInterval"));
            EditorGUILayout.PropertyField(serialized.FindProperty("includeFullImageInPreview"));
            serialized.ApplyModifiedProperties();
            using (new EditorGUI.DisabledScope(_capture.IsCapturing))
                if (GUILayout.Button("Capture now")) _capture.CaptureNow();
            using (new EditorGUI.DisabledScope(_capture.LastFrame == null))
                if (GUILayout.Button("Save current images + crop coordinates"))
                {
                    try { _saveError = null; EditorUtility.RevealInFinder(_capture.SaveLatest()); }
                    catch (System.Exception e) { _saveError = e.Message; }
                }
            if (_saveError != null) EditorGUILayout.HelpBox(_saveError, MessageType.Error);
            if (_capture.LastError != null) EditorGUILayout.HelpBox(_capture.LastError, MessageType.Warning);
            var frame = _capture.LastFrame;
            if (!ReferenceEquals(frame, _shownFrame)) LoadFrame(frame);
            if (frame != null)
            {
                EditorGUILayout.LabelField($"{frame.Source} | {frame.ImageWidth} × {frame.ImageHeight} | {frame.HandRois.Length} hand crop(s)");
                EditorGUILayout.LabelField(frame.CapturedAtUtc);
                if (!frame.MatchesScene)
                    EditorGUILayout.HelpBox("Static test images cannot be matched to live hand tracking. No hand crop is generated.", MessageType.Info);
                else if (frame.HandRois.Length == 0)
                    EditorGUILayout.HelpBox("No tracked hand projects into this frame. For the Editor mouse test, enable Allow Simulated Hands and Capture View Camera In Editor.", MessageType.Info);
                if (_full != null)
                {
                    var area = DrawImage(_full, "Full frame (green: left, cyan: right)");
                    foreach (var crop in frame.HandRois)
                    {
                        RectInt r = crop.PixelRect;
                        var box = new Rect(area.x + (float)r.x / frame.ImageWidth * area.width,
                            area.y + (1f - (float)r.yMax / frame.ImageHeight) * area.height,
                            (float)r.width / frame.ImageWidth * area.width, (float)r.height / frame.ImageHeight * area.height);
                        Handles.BeginGUI();
                        Handles.color = crop.Side == HomeCare.Guidance.HandSide.Left ? Color.green : Color.cyan;
                        Handles.DrawSolidRectangleWithOutline(box, Color.clear, Handles.color);
                        Handles.EndGUI();
                    }
                }
                if (_left != null) DrawImage(_left, "Left hand ROI");
                if (_right != null) DrawImage(_right, "Right hand ROI");
            }
            EditorGUILayout.EndScrollView();
        }

        static Rect DrawImage(Texture2D image, string label)
        {
            EditorGUILayout.LabelField(label);
            Rect area = GUILayoutUtility.GetAspectRect((float)image.width / image.height, GUILayout.MaxWidth(700));
            GUI.DrawTexture(area, image, ScaleMode.StretchToFill);
            return area;
        }

        void LoadFrame(CapturedFrame frame)
        {
            ClearTextures(); _shownFrame = frame;
            if (frame == null) return;
            _full = Decode(frame.Jpeg);
            foreach (var crop in frame.HandRois)
                if (crop.Side == HomeCare.Guidance.HandSide.Left) _left = Decode(crop.Jpeg); else _right = Decode(crop.Jpeg);
        }

        static Texture2D Decode(byte[] jpeg)
        {
            if (jpeg == null) return null;
            var texture = new Texture2D(2, 2);
            texture.LoadImage(jpeg);
            return texture;
        }

        void ClearTextures()
        {
            if (_full != null) DestroyImmediate(_full);
            if (_left != null) DestroyImmediate(_left);
            if (_right != null) DestroyImmediate(_right);
            _full = _left = _right = null; _shownFrame = null;
        }
    }
}
