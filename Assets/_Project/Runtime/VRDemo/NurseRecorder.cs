using System;
using System.IO;
using UnityEngine;

namespace AHC.VR
{
    /// <summary>Records the nurse's voice from the headset microphone as 16 kHz mono WAV, in memory only.</summary>
    public sealed class NurseRecorder
    {
        public const int MaxSeconds = 300;
        const int Rate = 16000;

        /// <summary>Editor only: use this clip instead of the microphone, to test without speaking.</summary>
        public AudioClip testClip;
        AudioClip _clip;
        string _device;
        float _startedAt;
        int _position;
        readonly float[] _window = new float[1600];

        public bool Recording { get; private set; }
        public float Seconds => Recording ? Mathf.Min(Time.realtimeSinceStartup - _startedAt, MaxSeconds) : 0;
        /// <summary>The microphone stopped by itself (time is up, or the headset was taken off).</summary>
        public bool Ended => Recording && (Seconds >= MaxSeconds || testClip == null && !Microphone.IsRecording(_device));

        /// <summary>Asks for the microphone once; calls back with whether it may be used.</summary>
        public static void RequestPermission(Action<bool> done)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            const string mic = UnityEngine.Android.Permission.Microphone;
            if (UnityEngine.Android.Permission.HasUserAuthorizedPermission(mic)) { done(true); return; }
            var callbacks = new UnityEngine.Android.PermissionCallbacks();
            callbacks.PermissionGranted += _ => done(true);
            callbacks.PermissionDenied += _ => done(false);
            UnityEngine.Android.Permission.RequestUserPermission(mic, callbacks);
#else
            done(true);
#endif
        }

        public void Start()
        {
            Cancel();
            if (testClip == null)
            {
                if (Microphone.devices.Length == 0) throw new InvalidOperationException("No microphone was found.");
                _device = null; // the system's default microphone (the headset's own on Quest)
                _clip = Microphone.Start(_device, false, MaxSeconds, Rate);
                if (_clip == null) throw new InvalidOperationException("The microphone could not be started.");
            }
            else _clip = testClip;
            _startedAt = Time.realtimeSinceStartup;
            _position = 0;
            Recording = true;
        }

        /// <summary>Call every frame while recording. Returns the current loudness, 0 to 1.</summary>
        public float Tick()
        {
            if (!Recording) return 0;
            // After the microphone stops, its position is lost, so remember the last one.
            int position = testClip != null ? Mathf.Min((int)(Seconds * _clip.frequency), _clip.samples) : Microphone.GetPosition(_device);
            if (position > _position) _position = position;
            int start = _position - _window.Length / _clip.channels;
            if (start < 0) return 0;
            _clip.GetData(_window, start);
            float peak = 0;
            foreach (float s in _window) peak = Mathf.Max(peak, Mathf.Abs(s));
            return Mathf.Clamp01(peak * 2.5f);
        }

        public void Cancel()
        {
            if (Recording && testClip == null) Microphone.End(_device);
            Recording = false;
            _clip = null;
        }

        /// <summary>Stops and returns the recording as a WAV file.</summary>
        public byte[] Finish()
        {
            if (!Recording) throw new InvalidOperationException("Nothing is being recorded.");
            Tick();
            var clip = _clip;
            int frames = testClip != null ? clip.samples : Seconds >= MaxSeconds ? clip.samples : _position;
            var data = new float[Mathf.Max(frames, 1) * clip.channels];
            clip.GetData(data, 0);
            int channels = clip.channels, frequency = clip.frequency;
            Cancel();
            return Wav(data, frames, channels, frequency);
        }

        // Mixes to mono and resamples when the device does not record at 16 kHz.
        public static byte[] Wav(float[] data, int frames, int channels, int frequency)
        {
            int count = (int)((long)frames * Rate / Math.Max(frequency, 1));
            using var stream = new MemoryStream(44 + count * 2);
            using var w = new BinaryWriter(stream);
            void Ascii(string s) { foreach (char c in s) w.Write((byte)c); }
            Ascii("RIFF"); w.Write(36 + count * 2); Ascii("WAVEfmt "); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16); Ascii("data"); w.Write(count * 2);
            float Mono(int frame)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++) sum += data[frame * channels + c];
                return sum / channels;
            }
            for (int i = 0; i < count; i++)
            {
                double at = (double)i * frequency / Rate;
                int a = Math.Min((int)at, frames - 1), b = Math.Min(a + 1, frames - 1);
                float value = frequency == Rate ? Mono(a) : Mathf.Lerp(Mono(a), Mono(b), (float)(at - a));
                w.Write((short)Mathf.Clamp(Mathf.RoundToInt(value * 32767f), -32768, 32767));
            }
            w.Flush();
            return stream.ToArray();
        }
    }
}
