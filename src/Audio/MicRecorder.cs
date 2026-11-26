using NAudio.Wave;

namespace Tajva.Audio;

public sealed record MicRecordingResult(float[] Samples, double DurationSeconds, float RmsLevel);

/// <summary>
/// マイク音声を 16kHz / 16bit / mono でメモリ上に録音する（ファイル非生成）。
/// </summary>
public sealed class MicRecorder : IDisposable
{
    public const int SampleRate = 16000;
    private readonly int _deviceIndex;
    private readonly object _lock = new();

    private WaveInEvent? _waveIn;
    private List<float>? _samples;
    private bool _isRecording;

    public bool IsRecording
    {
        get { lock (_lock) return _isRecording; }
    }

    public MicRecorder(int deviceIndex = -1)
    {
        _deviceIndex = deviceIndex;
    }

    public static IReadOnlyList<(int Index, string Name, int Channels)> ListDevices()
    {
        var list = new List<(int, string, int)>();
        int count = WaveInEvent.DeviceCount;
        for (int i = 0; i < count; i++)
        {
            var caps = WaveInEvent.GetCapabilities(i);
            list.Add((i, caps.ProductName, caps.Channels));
        }
        return list;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_isRecording) return;

            if (WaveInEvent.DeviceCount == 0)
            {
                throw new InvalidOperationException("利用可能なマイク入力デバイスが見つかりません。");
            }

            _samples = new List<float>(SampleRate * 10);
            _waveIn = new WaveInEvent
            {
                DeviceNumber = _deviceIndex >= 0 && _deviceIndex < WaveInEvent.DeviceCount ? _deviceIndex : 0,
                WaveFormat = new WaveFormat(SampleRate, 16, 1),
                BufferMilliseconds = 50
            };

            _waveIn.DataAvailable += OnDataAvailable;
            _waveIn.StartRecording();
            _isRecording = true;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        lock (_lock)
        {
            if (!_isRecording || _samples is null) return;

            int sampleCount = e.BytesRecorded / 2;
            for (int i = 0; i < sampleCount; i++)
            {
                short pcm = BitConverter.ToInt16(e.Buffer, i * 2);
                _samples.Add(pcm / 32768f);
            }
        }
    }

    public MicRecordingResult Stop()
    {
        WaveInEvent? waveIn;
        float[] data;

        lock (_lock)
        {
            if (!_isRecording)
            {
                return new MicRecordingResult(Array.Empty<float>(), 0.0, 0f);
            }

            _isRecording = false;
            waveIn = _waveIn;
            _waveIn = null;
            data = _samples?.ToArray() ?? Array.Empty<float>();
            _samples = null;
        }

        if (waveIn is not null)
        {
            try
            {
                waveIn.DataAvailable -= OnDataAvailable;
                waveIn.StopRecording();
            }
            finally
            {
                waveIn.Dispose();
            }
        }

        double duration = (double)data.Length / SampleRate;
        double sumSq = 0;
        for (int i = 0; i < data.Length; i++)
        {
            sumSq += data[i] * data[i];
        }
        float rms = data.Length > 0 ? (float)Math.Sqrt(sumSq / data.Length) : 0f;

        return new MicRecordingResult(data, duration, rms);
    }

    public void Dispose()
    {
        if (IsRecording)
        {
            Stop();
        }
    }
}
