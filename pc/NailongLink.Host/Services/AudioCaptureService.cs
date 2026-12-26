using Concentus;
using Concentus.Enums;
using NAudio.Wave;

namespace NailongLink.Host.Services;

/// <summary>
/// Captures Windows system audio via WASAPI Loopback, resamples to 48kHz stereo PCM16,
/// and encodes 10ms low-latency Opus frames via Concentus.
/// </summary>
public sealed class AudioCaptureService : IDisposable
{
    private WasapiLoopbackCapture? _capture;
    private IOpusEncoder? _encoder;
    private readonly List<short> _pcmAccum = new(4096);
    private readonly byte[] _opusOut = new byte[1276];
    private readonly object _lock = new();
    private uint _seq;
    private bool _running;
    private bool _muted;

    private const int TargetRate = 48000;
    private const int Channels = 2;
    private const int FrameSamples = 480; // 10ms @ 48kHz

    public event Action<byte[], uint, ulong>? AudioPacketReady;

    public bool IsMuted
    {
        get { lock (_lock) return _muted; }
        set { lock (_lock) _muted = value; }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_running) return;
            try
            {
                _encoder = OpusCodecFactory.CreateEncoder(TargetRate, Channels, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
                _encoder.Bitrate = 128000;
                _encoder.Complexity = 5;
                _encoder.UseVBR = true;
                _encoder.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;

                _capture = new WasapiLoopbackCapture();
                _capture.DataAvailable += OnDataAvailable;
                _capture.RecordingStopped += (_, _) => { };
                _capture.StartRecording();
                _running = true;
            }
            catch
            {
                StopInternal();
            }
        }
    }

    public void Stop()
    {
        lock (_lock) StopInternal();
    }

    private void StopInternal()
    {
        _running = false;
        if (_capture != null)
        {
            try { _capture.StopRecording(); } catch { }
            _capture.DataAvailable -= OnDataAvailable;
            _capture.Dispose();
            _capture = null;
        }
        _pcmAccum.Clear();
        _encoder = null;
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _capture == null) return;
        lock (_lock)
        {
            if (!_running || _muted || _encoder == null) return;

            var wf = _capture.WaveFormat;
            int srcRate = wf.SampleRate;
            int srcCh = wf.Channels;

            // Decode float32 IEEE (WASAPI standard) or PCM16 into interleaved stereo 48kHz short[]
            if (wf.Encoding == WaveFormatEncoding.IeeeFloat && wf.BitsPerSample == 32)
            {
                int frameCount = e.BytesRecorded / (4 * srcCh);
                double ratio = (double)TargetRate / srcRate;
                int outFrames = (int)Math.Round(frameCount * ratio);
                for (int i = 0; i < outFrames; i++)
                {
                    int si = Math.Min(frameCount - 1, (int)(i / ratio));
                    int byteIdx = si * 4 * srcCh;
                    float l = BitConverter.ToSingle(e.Buffer, byteIdx);
                    float r = srcCh >= 2 ? BitConverter.ToSingle(e.Buffer, byteIdx + 4) : l;
                    _pcmAccum.Add((short)Math.Clamp(l * 32767f, short.MinValue, short.MaxValue));
                    _pcmAccum.Add((short)Math.Clamp(r * 32767f, short.MinValue, short.MaxValue));
                }
            }
            else if (wf.BitsPerSample == 16)
            {
                int frameCount = e.BytesRecorded / (2 * srcCh);
                double ratio = (double)TargetRate / srcRate;
                int outFrames = (int)Math.Round(frameCount * ratio);
                for (int i = 0; i < outFrames; i++)
                {
                    int si = Math.Min(frameCount - 1, (int)(i / ratio));
                    int byteIdx = si * 2 * srcCh;
                    short l = BitConverter.ToInt16(e.Buffer, byteIdx);
                    short r = srcCh >= 2 ? BitConverter.ToInt16(e.Buffer, byteIdx + 2) : l;
                    _pcmAccum.Add(l);
                    _pcmAccum.Add(r);
                }
            }

            const int samplesPerPacket = FrameSamples * Channels;
            while (_pcmAccum.Count >= samplesPerPacket)
            {
                var frame = _pcmAccum.GetRange(0, samplesPerPacket).ToArray();
                _pcmAccum.RemoveRange(0, samplesPerPacket);
                int encoded = _encoder.Encode(frame.AsSpan(), FrameSamples, _opusOut.AsSpan(), _opusOut.Length);
                if (encoded > 0)
                {
                    var packet = new byte[encoded];
                    Buffer.BlockCopy(_opusOut, 0, packet, 0, encoded);
                    AudioPacketReady?.Invoke(packet, unchecked(++_seq), NativeCaptureEngine.NowUs());
                }
            }
        }
    }

    public void Dispose() => Stop();
}
