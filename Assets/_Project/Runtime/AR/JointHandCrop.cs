using System;

namespace HomeCare.AR
{
    // Original image coordinates. Expand immediately to include all visible joints.
    // Contract gradually to avoid recentering the interaction on every sample.
    public sealed class JointHandCrop
    {
        (int left, int bottom, int right, int top)? _previous;
        int _width, _height;
        public void Reset() => _previous = null;

        public (int left, int bottom, int right, int top)? Next(int width, int height,
            (int left, int bottom, int right, int top)? leftHand,
            (int left, int bottom, int right, int top)? rightHand)
        {
            if (width != _width || height != _height) Reset();
            _width = width; _height = height;
            var bounds = leftHand ?? rightHand;
            if (!bounds.HasValue) { Reset(); return null; }
            var box = bounds.Value;
            if (rightHand.HasValue)
            {
                var b = rightHand.Value;
                box = (Math.Min(box.left, b.left), Math.Min(box.bottom, b.bottom),
                       Math.Max(box.right, b.right), Math.Max(box.top, b.top));
            }
            if (_previous.HasValue)
            {
                var old = _previous.Value;
                box = (Math.Min(box.left, (old.left + box.left) / 2),
                       Math.Min(box.bottom, (old.bottom + box.bottom) / 2),
                       Math.Max(box.right, (old.right + box.right) / 2),
                       Math.Max(box.top, (old.top + box.top) / 2));
            }
            _previous = box;
            // Never substitute an uncropped image when the hands span the entire view.
            return box.left == 0 && box.bottom == 0 && box.right == width && box.top == height ? null : _previous;
        }
    }
}
