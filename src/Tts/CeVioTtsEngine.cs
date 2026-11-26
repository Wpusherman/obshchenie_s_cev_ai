using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Tajva.Config;

namespace Tajva.Tts;

/// <summary>
/// CeVIO AI COM 連携エンジン。
/// - OutputWaveToFile は一切使用せず、Speak(text) で直接再生する（wav非生成）。
/// - 専用 STA スレッド上で COM オブジェクトを生成・操作する。
/// - 起動時に StartHost(false)、終了時に CloseHost(0) を呼び出す。
/// </summary>
public sealed class CeVioTtsEngine : IDisposable
{
    private const string ServiceControlProgId = "CeVIO.Talk.RemoteService2.ServiceControl2V40";
    private const string TalkerProgId = "CeVIO.Talk.RemoteService2.Talker2V40";

    private readonly AppConfig _config;
    private readonly BlockingCollection<Action> _staQueue = new();
    private readonly Thread _staThread;

    private IServiceControl2V40? _serviceControl;
    private ITalker2V40? _talker;
    private bool _disposed;
    private bool _initialized;

    public IReadOnlyList<string> AvailableCasts { get; private set; } = Array.Empty<string>();
    public string CurrentCast { get; private set; } = "";
    public string HostVersion { get; private set; } = "";

    public CeVioTtsEngine(AppConfig config)
    {
        _config = config;
        _staThread = new Thread(StaLoop)
        {
            IsBackground = true,
            Name = "CeVIO-COM-STA"
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();
    }

    private void StaLoop()
    {
        foreach (var work in _staQueue.GetConsumingEnumerable())
        {
            work();
        }
    }

    private Task<T> InvokeOnStaAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _staQueue.Add(() =>
        {
            try
            {
                tcs.SetResult(func());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    private Task InvokeOnStaAsync(Action action) => InvokeOnStaAsync(() =>
    {
        action();
        return true;
    });

    /// <summary>
    /// CeVIO AI を常駐起動し（StartHost(false)）、Talker2V40 を初期化する。
    /// </summary>
    public async Task InitializeAsync()
    {
        if (_initialized) return;

        await InvokeOnStaAsync(() =>
        {
            var scType = Type.GetTypeFromProgID(ServiceControlProgId)
                ?? throw new InvalidOperationException($"COM ProgID '{ServiceControlProgId}' が登録されていません。CeVIO AI がインストールされているか確認してください。");

            var talkerType = Type.GetTypeFromProgID(TalkerProgId)
                ?? throw new InvalidOperationException($"COM ProgID '{TalkerProgId}' が登録されていません。");

            _serviceControl = (IServiceControl2V40)(Activator.CreateInstance(scType)
                ?? throw new InvalidOperationException("ServiceControl2V40 の生成に失敗しました。"));

            // 絶対制約5: 起動時 StartHost(false)
            int startResult = _serviceControl.StartHost(false);
            if (startResult != 0 && !_serviceControl.IsHostStarted)
            {
                throw new InvalidOperationException($"CeVIO AI の起動に失敗しました (HostStartResult={startResult})。");
            }

            HostVersion = _serviceControl.HostVersion ?? "";

            _talker = (ITalker2V40)(Activator.CreateInstance(talkerType)
                ?? throw new InvalidOperationException("Talker2V40 の生成に失敗しました。"));

            var casts = new List<string>();
            var available = _talker.AvailableCasts;
            int len = available.Length;
            for (int i = 0; i < len; i++)
            {
                string? name = available.At(i);
                if (!string.IsNullOrEmpty(name))
                {
                    casts.Add(name);
                }
            }
            AvailableCasts = casts;

            if (casts.Count == 0)
            {
                throw new InvalidOperationException("CeVIO AI に利用可能なトークキャストが見つかりません。");
            }

            string targetCast = !string.IsNullOrWhiteSpace(_config.Cast) && casts.Contains(_config.Cast)
                ? _config.Cast
                : casts[0];

            if (!string.IsNullOrWhiteSpace(_config.Cast) && !casts.Contains(_config.Cast))
            {
                Console.WriteLine($"[CeVIO] 指定キャスト '{_config.Cast}' が見つかりません。'{targetCast}' を使用します。");
            }

            _talker.Cast = targetCast;
            CurrentCast = targetCast;

            _talker.Volume = ClampParam(_config.Volume);
            _talker.Speed = ClampParam(_config.Speed);
            _talker.Tone = ClampParam(_config.Tone);
            _talker.ToneScale = ClampParam(_config.ToneScale);
            _talker.Alpha = ClampParam(_config.Alpha);

            _initialized = true;
        });
    }

    /// <summary>
    /// 発話前にテキストの再生予想秒数を取得する（GetTextDuration）。
    /// </summary>
    public async Task<double> GetTextDurationAsync(string text)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(text)) return 0.0;

        return await InvokeOnStaAsync(() => _talker!.GetTextDuration(text));
    }

    /// <summary>
    /// 感情パラメータ（元気/普通/怒り/哀しみ など）を設定する。
    /// </summary>
    public async Task SetEmotionsAsync(IReadOnlyDictionary<string, uint> emotions)
    {
        EnsureInitialized();
        if (emotions.Count == 0) return;

        await InvokeOnStaAsync(() =>
        {
            var components = _talker!.Components;
            foreach (var (name, value) in emotions)
            {
                try
                {
                    var comp = components.ByName(name);
                    if (comp is not null)
                    {
                        comp.Value = ClampParam(value);
                    }
                }
                catch
                {
                    // キャストによって存在しない感情名がある場合は無視
                }
            }
        });
    }

    /// <summary>
    /// 現在キャストが持つ感情コンポーネント名一覧を返す。
    /// </summary>
    public async Task<IReadOnlyList<string>> GetComponentNamesAsync()
    {
        EnsureInitialized();
        return await InvokeOnStaAsync(() =>
        {
            var names = new List<string>();
            var components = _talker!.Components;
            int len = components.Length;
            for (int i = 0; i < len; i++)
            {
                var comp = components.At(i);
                if (!string.IsNullOrEmpty(comp.Name))
                {
                    names.Add($"{comp.Name}={comp.Value}");
                }
            }
            return (IReadOnlyList<string>)names;
        });
    }

    /// <summary>
    /// Speak(text) で直接再生し、完了またはキャンセルまで非同期待機する。
    /// キャンセルされた場合は即座に Stop() を呼び出して再生を中断する。
    /// </summary>
    public async Task<bool> SpeakAndWaitAsync(string text, CancellationToken ct = default)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(text)) return true;

        // 絶対制約1: OutputWaveToFile は使わず Speak(text) のみで直接再生
        ISpeakingState2 state = await InvokeOnStaAsync(() => _talker!.Speak(text));

        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                await StopAsync();
                return false;
            }

            bool completed = await InvokeOnStaAsync(() => state.IsCompleted);
            if (completed)
            {
                bool succeeded = await InvokeOnStaAsync(() => state.IsSucceeded);
                return succeeded;
            }

            try
            {
                await Task.Delay(25, ct);
            }
            catch (OperationCanceledException)
            {
                await StopAsync();
                return false;
            }
        }
    }

    /// <summary>
    /// 絶対制約3: 発話を即座に停止する（Stop()）。
    /// </summary>
    public async Task<bool> StopAsync()
    {
        if (!_initialized || _disposed) return false;
        return await InvokeOnStaAsync(() => _talker!.Stop());
    }

    private void EnsureInitialized()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(CeVioTtsEngine));
        if (!_initialized) throw new InvalidOperationException("CeVioTtsEngine が初期化されていません。先に InitializeAsync() を呼んでください。");
    }

    private static uint ClampParam(uint value) => value > 100 ? 100 : value;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_initialized)
            {
                InvokeOnStaAsync(() =>
                {
                    try { _talker?.Stop(); } catch { }

                    // 絶対制約5: 終了時 CloseHost(0)
                    try { _serviceControl?.CloseHost(0); } catch { }

                    ReleaseComObjectSafe(_talker);
                    ReleaseComObjectSafe(_serviceControl);
                    _talker = null;
                    _serviceControl = null;
                }).GetAwaiter().GetResult();
            }
        }
        catch
        {
            // 終了処理中の例外は握りつぶす
        }
        finally
        {
            _staQueue.CompleteAdding();
            _staThread.Join(TimeSpan.FromSeconds(3));
            _staQueue.Dispose();
        }
    }

    private static void ReleaseComObjectSafe(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try { Marshal.FinalReleaseComObject(comObj); } catch { }
        }
    }
}
