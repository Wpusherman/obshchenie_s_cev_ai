using System.Diagnostics;
using System.Text;
using Tajva.Config;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

namespace Tajva.Stt;

public sealed record TranscriptionResult(string Text, TimeSpan Elapsed, string RuntimeBackend);

/// <summary>
/// Whisper.net (whisper.cpp) による 1プロセス内 ローカルGPU音声認識エンジン。
/// </summary>
public sealed class WhisperSttEngine : IDisposable
{
    private readonly AppConfig _config;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;
    private bool _disposed;

    public string LoadedRuntime { get; private set; } = "Unknown";

    public WhisperSttEngine(AppConfig config)
    {
        _config = config;
    }

    public void Initialize()
    {
        if (_processor is not null) return;

        string modelPath = AppConfig.ResolveAppPath(_config.SttModelPath, preferExisting: true);
        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException(
                $"Whisper モデルファイルが見つかりません: {modelPath}\n" +
                "`Tajva.exe --download-model` を実行して ggml-large-v3-turbo-q8_0.bin を取得してください。",
                modelPath);
        }

        // stt_use_gpu=true なら GPU (Vulkan / CUDA) を優先し、false なら CPU のみ使用
        RuntimeOptions.RuntimeLibraryOrder = _config.SttUseGpu
            ? [
                RuntimeLibrary.Vulkan,
                RuntimeLibrary.Cuda,
                RuntimeLibrary.Cpu,
                RuntimeLibrary.CpuNoAvx
              ]
            : [
                RuntimeLibrary.Cpu,
                RuntimeLibrary.CpuNoAvx
              ];

        var sw = Stopwatch.StartNew();
        using var logSub = LogProvider.AddLogger((level, message) =>
        {
            if (message is not null && (level == WhisperLogLevel.Error
                || (level == WhisperLogLevel.Info && (message.Contains("ggml_vulkan:", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("Vulkan0 total size", StringComparison.OrdinalIgnoreCase)))))
            {
                Console.WriteLine($"[Whisper] {message.Trim()}");
            }
        });

        try
        {
            _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions
            {
                UseGpu = _config.SttUseGpu,
                GpuDevice = Math.Max(0, _config.SttGpuDevice)
            });
        }
        catch (Exception ex) when (_config.SttUseGpu)
        {
            Console.WriteLine($"[STT] GPU での初期化に失敗したため CPU モードへ自動フォールバックします: {ex.Message}");
            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
            _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = false });
        }

        LoadedRuntime = RuntimeOptions.LoadedLibrary?.ToString() ?? "Default";

        var builder = _factory.CreateBuilder()
            .WithLanguage(string.IsNullOrWhiteSpace(_config.SttLanguage) ? "ja" : _config.SttLanguage)
            .WithNoContext()
            .WithSingleSegment();

        _processor = builder.Build();
        sw.Stop();
        Console.WriteLine($"[STT] モデル読み込み完了 ({sw.ElapsedMilliseconds} ms, Runtime={LoadedRuntime}, Model={Path.GetFileName(modelPath)})");
    }

    /// <summary>
    /// 起動時に1回ダミー推論を回して Vulkan シェーダーをウォームアップする。
    /// 以降の音声認識を ~0.4 秒程度まで高速化する。
    /// </summary>
    public async Task WarmupAsync(CancellationToken ct = default)
    {
        var silence = new float[16000];
        var res = await TranscribeAsync(silence, ct);
        Console.WriteLine($"[STT] ウォームアップ完了 ({res.Elapsed.TotalMilliseconds:F0} ms, Runtime={res.RuntimeBackend})");
    }

    public async Task<TranscriptionResult> TranscribeAsync(float[] samples16kMono, CancellationToken ct = default)
    {
        if (_processor is null)
        {
            throw new InvalidOperationException("WhisperSttEngine が初期化されていません。先に Initialize() を呼んでください。");
        }

        if (samples16kMono.Length == 0)
        {
            return new TranscriptionResult("", TimeSpan.Zero, LoadedRuntime);
        }

        await _gate.WaitAsync(ct);
        try
        {
            var sw = Stopwatch.StartNew();
            var sb = new StringBuilder();

            await foreach (var segment in _processor.ProcessAsync(samples16kMono, ct))
            {
                var part = segment.Text?.Trim();
                if (!string.IsNullOrWhiteSpace(part))
                {
                    sb.Append(part);
                }
            }

            sw.Stop();
            string cleaned = CleanTranscript(sb.ToString());
            return new TranscriptionResult(cleaned, sw.Elapsed, LoadedRuntime);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string CleanTranscript(string raw)
    {
        var text = raw.Trim();
        // Whisper の無音ハルシネーションでありがちなノイズ記号を軽く除去
        if (text is "(音楽)" or "[音楽]" or "ご視聴ありがとうございました。" or "ご視聴ありがとうございました")
        {
            return "";
        }
        return text;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _processor?.Dispose();
        _factory?.Dispose();
        _gate.Dispose();
    }
}
