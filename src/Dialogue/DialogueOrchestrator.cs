using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Tajva.Audio;
using Tajva.Config;
using Tajva.Llm;
using Tajva.Stt;
using Tajva.Tts;

namespace Tajva.Dialogue;

public sealed record TurnExecutionSummary(
    int SpokenSentenceCount,
    int BufferedContinuationCount,
    double SpokenSeconds,
    double BudgetSeconds,
    bool WasTruncatedByBudget,
    bool WasInterrupted,
    string FullAssistantText);

/// <summary>
/// 録音 → STT → LLM ストリーミング → GetTextDuration 予算制御 → CeVIO Speak() を
/// 1プロセス内で統合制御するヘッドレス対話オーケストレータ。
/// </summary>
public sealed class DialogueOrchestrator : IDisposable
{
    private readonly AppConfig _config;
    private readonly MicRecorder _mic;
    private readonly WhisperSttEngine? _stt;
    private readonly OpenAiCompatibleLlmClient _llm;
    private readonly CeVioTtsEngine _tts;
    private readonly ConversationHistory _history;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _recordGate = new(1, 1);
    private readonly Queue<string> _continuationQueue = new();
    private CancellationTokenSource? _activeTurnCts;
    private Task? _activeTurnTask;
    private IReadOnlyList<string> _castComponentNames = Array.Empty<string>();
    private bool _disposed;

    public DialogueMode CurrentMode { get; private set; } = DialogueMode.Buddy;

    public int PendingContinuationCount
    {
        get { lock (_stateLock) return _continuationQueue.Count; }
    }

    public double CurrentBudgetSeconds => CurrentMode switch
    {
        DialogueMode.Buddy => _config.BudgetBuddy,
        DialogueMode.Explain => _config.BudgetExplain,
        _ => _config.BudgetBuddy
    };

    public DialogueOrchestrator(
        AppConfig config,
        MicRecorder mic,
        WhisperSttEngine? stt,
        OpenAiCompatibleLlmClient llm,
        CeVioTtsEngine tts,
        ConversationHistory history)
    {
        _config = config;
        _mic = mic;
        _stt = stt;
        _llm = llm;
        _tts = tts;
        _history = history;
    }

    public async Task InitializeComponentsAsync()
    {
        _castComponentNames = await _tts.GetComponentNamesAsync();
    }

    /// <summary>
    /// 絶対制約3: 現在の発話・LLMストリームを即座に中断し、CeVIO.Stop() を実行する。
    /// </summary>
    public async Task InterruptAsync()
    {
        CancellationTokenSource? ctsToCancel;
        Task? taskToAwait;

        lock (_stateLock)
        {
            ctsToCancel = _activeTurnCts;
            taskToAwait = _activeTurnTask;
            _activeTurnCts = null;
            _activeTurnTask = null;
        }

        if (ctsToCancel is not null)
        {
            try { ctsToCancel.Cancel(); } catch { }
        }

        await _tts.StopAsync();

        if (taskToAwait is not null)
        {
            try
            {
                await taskToAwait.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // キャンセル例外やタイムアウトは無視
            }
        }

        ctsToCancel?.Dispose();
    }

    /// <summary>
    /// 録音開始（Push-to-Talk の押下時 / トグル開始時）。進行中の発話を即時割り込み停止する。
    /// </summary>
    public async Task StartRecordingAsync()
    {
        await _recordGate.WaitAsync();
        try
        {
            if (_mic.IsRecording) return;

            // 新しい発話の開始 → 現在の再生・生成を即座に割り込み停止
            await InterruptAsync();
            _mic.Start();
            bool isPtt = _config.RecordMode.Equals("ptt", StringComparison.OrdinalIgnoreCase);
            string hint = isPtt ? "キーを離すと認識開始" : "もう一度ホットキーで停止";
            Console.WriteLine($"\n[● 録音開始] ({CurrentMode}モード / {hint})");
        }
        finally
        {
            _recordGate.Release();
        }
    }

    /// <summary>
    /// 録音停止 → Whisper STT → LLM ストリーミング → CeVIO 発話（Push-to-Talk の解放時 / トグル停止時）。
    /// </summary>
    public async Task StopRecordingAndProcessAsync()
    {
        MicRecordingResult rec;
        await _recordGate.WaitAsync();
        try
        {
            if (!_mic.IsRecording) return;
            rec = _mic.Stop();
        }
        finally
        {
            _recordGate.Release();
        }

        Console.WriteLine($"[■ 録音停止] {rec.DurationSeconds:F2} 秒 (RMS={rec.RmsLevel:F4})");

        if (rec.DurationSeconds < 0.25 || rec.RmsLevel < 0.0008f)
        {
            Console.WriteLine("[STT] 音声が短すぎるか無音のためスキップしました。");
            return;
        }

        if (_stt is null)
        {
            Console.WriteLine("[STT] Whisper エンジンが未初期化です。");
            return;
        }

        var sttResult = await _stt.TranscribeAsync(rec.Samples);
        Console.WriteLine($"[You] ({sttResult.Elapsed.TotalMilliseconds:F0} ms) {sttResult.Text}");

        if (string.IsNullOrWhiteSpace(sttResult.Text))
        {
            Console.WriteLine("[STT] 認識テキストが空でした。");
            return;
        }

        StartTurnInBackground(ct => RunUserTurnInternalAsync(sttResult.Text, ct));
    }

    /// <summary>
    /// トグル方式（record_mode="toggle"）時の録音開始／停止。
    /// </summary>
    public async Task ToggleRecordingAsync()
    {
        if (!_mic.IsRecording)
        {
            await StartRecordingAsync();
        }
        else
        {
            await StopRecordingAndProcessAsync();
        }
    }

    /// <summary>
    /// モード切替ホットキー（buddy ⇔ explain）。画面を見ずに分かるよう短く音声通知する。
    /// </summary>
    public async Task ToggleModeAsync(bool speakAnnouncement = true)
    {
        await InterruptAsync();

        CurrentMode = CurrentMode == DialogueMode.Buddy
            ? DialogueMode.Explain
            : DialogueMode.Buddy;

        string model = _llm.GetModelForMode(CurrentMode);
        double budget = CurrentBudgetSeconds;
        Console.WriteLine($"\n[Mode] {CurrentMode} モードへ切替 (予算={budget:F0}秒, モデル={model})");

        if (speakAnnouncement)
        {
            string cue = CurrentMode == DialogueMode.Buddy
                ? "バディモードに切り替えたよ。"
                : "解説モードに切り替えたよ。";

            StartTurnInBackground(async ct =>
            {
                await _tts.SpeakAndWaitAsync(cue, ct);
            });
        }
    }

    /// <summary>
    /// 予算超過で打ち切ってメモリに保持していた続きを再開する（hotkey_replay）。
    /// </summary>
    public async Task ReplayContinuationAsync()
    {
        await InterruptAsync();

        List<string> pending;
        lock (_stateLock)
        {
            if (_continuationQueue.Count == 0)
            {
                Console.WriteLine("\n[Replay] 保持している続きはありません。");
                return;
            }
            pending = new List<string>(_continuationQueue);
            _continuationQueue.Clear();
        }

        Console.WriteLine($"\n[Replay] 保持していた続き {pending.Count} 文を再開します (予算={CurrentBudgetSeconds:F0}秒)...");
        StartTurnInBackground(ct => SpeakSequenceWithBudgetAsync(pending, CurrentBudgetSeconds, ct));
    }

    /// <summary>
    /// テキスト入力から 1 ターン（LLM ストリーミング → 予算制御 → CeVIO 直接再生）を完了まで実行する。
    /// </summary>
    public async Task<TurnExecutionSummary> ProcessTextTurnAndWaitAsync(string userText)
    {
        await InterruptAsync();

        var cts = new CancellationTokenSource();
        Task<TurnExecutionSummary> task;
        lock (_stateLock)
        {
            _activeTurnCts = cts;
            task = RunUserTurnInternalAsync(userText, cts.Token);
            _activeTurnTask = task;
        }

        return await task;
    }

    /// <summary>
    /// 任意の文ストリームを予算制御付きで CeVIO 再生する（単体テスト・Step 5/6 検証にも利用）。
    /// </summary>
    public async Task<TurnExecutionSummary> SpeakStreamWithBudgetAsync(
        IAsyncEnumerable<string> sentences,
        double budgetSeconds,
        CancellationToken ct)
    {
        // 新しい発話開始時に前回の続きバッファをリセット
        lock (_stateLock)
        {
            _continuationQueue.Clear();
        }

        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });

        var fullText = new StringBuilder();
        Exception? producerError = null;

        // Producer: LLM から文単位で受信し即座に Channel へ投入（全文生成を待たない）
        var producerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var sentence in sentences.WithCancellation(ct))
                {
                    if (string.IsNullOrWhiteSpace(sentence)) continue;
                    if (fullText.Length > 0) fullText.Append(' ');
                    fullText.Append(sentence);
                    await channel.Writer.WriteAsync(sentence, ct);
                }
            }
            catch (OperationCanceledException)
            {
                // 割り込み時は静かに終了
            }
            catch (Exception ex)
            {
                producerError = ex;
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        // Consumer: 文が届き次第 GetTextDuration で事前見積もり → 予算内なら Speak()、超過なら続き保持
        double usedSeconds = 0.0;
        int spokenCount = 0;
        int bufferedCount = 0;
        bool truncated = false;
        bool interrupted = false;

        try
        {
            await foreach (var sentence in channel.Reader.ReadAllAsync(ct))
            {
                if (truncated)
                {
                    lock (_stateLock) _continuationQueue.Enqueue(sentence);
                    bufferedCount++;
                    continue;
                }

                // 絶対制約2: 発話前に GetTextDuration(text) で秒数を見積もる
                double estimated = await _tts.GetTextDurationAsync(sentence);

                if (usedSeconds + estimated > budgetSeconds)
                {
                    // 1文目から予算超過する場合は読点「、」単位で収まる部分だけ喋り、残りを続きへ
                    if (spokenCount == 0 && sentence.Contains('、'))
                    {
                        var (head, tail) = await SplitFirstSentenceWithinBudgetAsync(sentence, budgetSeconds);
                        if (!string.IsNullOrWhiteSpace(head))
                        {
                            double headDur = await _tts.GetTextDurationAsync(head);
                            await ApplyEmotionIfEnabledAsync(head);
                            Console.WriteLine($"[AI #{spokenCount + 1} est={headDur:F2}s / {usedSeconds + headDur:F2}s/{budgetSeconds:F0}s] {head}");
                            bool ok = await _tts.SpeakAndWaitAsync(head, ct);
                            if (!ok || ct.IsCancellationRequested)
                            {
                                interrupted = true;
                                break;
                            }
                            usedSeconds += headDur;
                            spokenCount++;
                        }

                        truncated = true;
                        if (!string.IsNullOrWhiteSpace(tail))
                        {
                            lock (_stateLock) _continuationQueue.Enqueue(tail);
                            bufferedCount++;
                        }
                        Console.WriteLine($"[Budget] 発話予算 ({budgetSeconds:F0}秒) を超えるため手前で打ち切りました。続きは {_config.HotkeyReplay} で再開できます。");
                        continue;
                    }

                    // 予算超過しそうな文の手前で打ち切り、この文以降を続きバッファへ保持
                    truncated = true;
                    lock (_stateLock) _continuationQueue.Enqueue(sentence);
                    bufferedCount++;
                    Console.WriteLine($"[Budget] 次の文 ({estimated:F2}秒) で予算 ({budgetSeconds:F0}秒) を超えるため手前で打ち切り (累計 {usedSeconds:F2}秒)。続きは {_config.HotkeyReplay} で再開できます。");
                    continue;
                }

                await ApplyEmotionIfEnabledAsync(sentence);
                Console.WriteLine($"[AI #{spokenCount + 1} est={estimated:F2}s / {usedSeconds + estimated:F2}s/{budgetSeconds:F0}s] {sentence}");

                bool spokenOk = await _tts.SpeakAndWaitAsync(sentence, ct);
                if (!spokenOk || ct.IsCancellationRequested)
                {
                    interrupted = true;
                    break;
                }

                usedSeconds += estimated;
                spokenCount++;
            }
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
            await _tts.StopAsync();
        }

        await producerTask;

        if (producerError is not null && !interrupted)
        {
            Console.WriteLine($"[LLM Error] {producerError.Message}");
        }

        return new TurnExecutionSummary(
            spokenCount,
            bufferedCount,
            usedSeconds,
            budgetSeconds,
            truncated,
            interrupted,
            fullText.ToString());
    }

    private async Task<TurnExecutionSummary> RunUserTurnInternalAsync(string userText, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var mode = CurrentMode;
        double budget = CurrentBudgetSeconds;
        var recentHistory = _history.GetRecentMessages();

        Console.WriteLine($"[Turn] mode={mode}, model={_llm.GetModelForMode(mode)}, budget={budget:F0}s, history={recentHistory.Count}件");

        var sentenceStream = _llm.StreamSentencesAsync(userText, recentHistory, mode, ct);
        var summary = await SpeakStreamWithBudgetAsync(sentenceStream, budget, ct);

        if (!summary.WasInterrupted && !string.IsNullOrWhiteSpace(summary.FullAssistantText))
        {
            _history.AddTurn(userText, summary.FullAssistantText);
        }

        sw.Stop();
        Console.WriteLine(
            $"[Turn 完了] {sw.ElapsedMilliseconds} ms | 発話={summary.SpokenSentenceCount}文 ({summary.SpokenSeconds:F2}s/{summary.BudgetSeconds:F0}s) | 保留={summary.BufferedContinuationCount}文 | 割り込み={summary.WasInterrupted}");

        return summary;
    }

    private async Task SpeakSequenceWithBudgetAsync(IReadOnlyList<string> sentences, double budgetSeconds, CancellationToken ct)
    {
        double used = 0.0;
        int spoken = 0;
        bool truncated = false;

        foreach (var sentence in sentences)
        {
            if (ct.IsCancellationRequested)
            {
                await _tts.StopAsync();
                return;
            }

            if (truncated)
            {
                lock (_stateLock) _continuationQueue.Enqueue(sentence);
                continue;
            }

            double est = await _tts.GetTextDurationAsync(sentence);
            if (spoken > 0 && used + est > budgetSeconds)
            {
                truncated = true;
                lock (_stateLock) _continuationQueue.Enqueue(sentence);
                Console.WriteLine($"[Replay Budget] 再び予算 ({budgetSeconds:F0}秒) に達したため残りを保持します。");
                continue;
            }

            await ApplyEmotionIfEnabledAsync(sentence);
            Console.WriteLine($"[Replay #{spoken + 1} est={est:F2}s] {sentence}");
            bool ok = await _tts.SpeakAndWaitAsync(sentence, ct);
            if (!ok || ct.IsCancellationRequested) return;

            used += est;
            spoken++;
        }
    }

    private async Task<(string Head, string Tail)> SplitFirstSentenceWithinBudgetAsync(string sentence, double budgetSeconds)
    {
        var clauses = sentence.Split('、');
        var head = new StringBuilder();
        int idx = 0;

        for (; idx < clauses.Length; idx++)
        {
            string candidate = head.Length == 0 ? clauses[idx] : $"{head}、{clauses[idx]}";
            double dur = await _tts.GetTextDurationAsync(candidate);
            if (dur > budgetSeconds)
            {
                break;
            }
            if (head.Length > 0) head.Append('、');
            head.Append(clauses[idx]);
        }

        string tail = idx < clauses.Length ? string.Join('、', clauses.Skip(idx)) : "";
        return (head.ToString(), tail);
    }

    private async Task ApplyEmotionIfEnabledAsync(string sentence)
    {
        if (!_config.EmotionEnabled || _castComponentNames.Count == 0)
            return;

        var emotions = EmotionAnalyzer.Analyze(sentence, _castComponentNames);
        if (emotions.Count > 0)
        {
            await _tts.SetEmotionsAsync(emotions);
        }
    }

    private void StartTurnInBackground(Func<CancellationToken, Task> work)
    {
        var cts = new CancellationTokenSource();
        lock (_stateLock)
        {
            _activeTurnCts = cts;
            _activeTurnTask = Task.Run(async () =>
            {
                try
                {
                    await work(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // 正常な割り込み
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Error] ターン実行中にエラーが発生しました: {ex.Message}");
                }
            }, CancellationToken.None);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { InterruptAsync().GetAwaiter().GetResult(); } catch { }
        _recordGate.Dispose();
    }
}
