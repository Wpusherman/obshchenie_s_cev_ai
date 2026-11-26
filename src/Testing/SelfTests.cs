using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Tajva.Audio;
using Tajva.Config;
using Tajva.Dialogue;
using Tajva.Input;
using Tajva.Llm;
using Tajva.Stt;
using Tajva.Tts;

namespace Tajva.Testing;

/// <summary>
/// 段階別の動作確認・セルフテストコマンド群（ステップ1〜7）。
/// </summary>
public static class SelfTests
{
    public static void ListMics()
    {
        var devices = MicRecorder.ListDevices();
        Console.WriteLine($"[Mic] 検出デバイス数: {devices.Count}");
        foreach (var (index, name, channels) in devices)
        {
            Console.WriteLine($"  [{index}] {name} ({channels}ch)");
        }
    }

    public static async Task RunCeVioTestAsync(AppConfig config, string text)
    {
        Console.WriteLine("[Step 1] CeVIO AI COM 連携テストを開始します...");
        using var tts = new CeVioTtsEngine(config);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\n[Step 1] 中断シグナル受信。停止中...");
            _ = tts.StopAsync();
        };

        await tts.InitializeAsync();
        Console.WriteLine($"[CeVIO] HostVersion: {tts.HostVersion}");
        Console.WriteLine($"[CeVIO] 利用可能キャスト: {string.Join(", ", tts.AvailableCasts)}");
        Console.WriteLine($"[CeVIO] 選択キャスト: {tts.CurrentCast}");

        var components = await tts.GetComponentNamesAsync();
        Console.WriteLine($"[CeVIO] 感情パラメータ: {string.Join(", ", components)}");

        double duration = await tts.GetTextDurationAsync(text);
        Console.WriteLine($"[CeVIO] GetTextDuration: {duration:F2} 秒");
        Console.WriteLine($"[CeVIO] Speak() 開始: \"{text}\"");

        bool ok = await tts.SpeakAndWaitAsync(text);
        Console.WriteLine($"[CeVIO] Speak() 完了: succeeded={ok}");
    }

    public static async Task RunSttSelfTestAsync(AppConfig config)
    {
        Console.WriteLine("[Step 2] Whisper GPU ロード＆スモークテストを開始します...");
        ListMics();

        using var stt = new WhisperSttEngine(config);
        stt.Initialize();

        var silence = new float[MicRecorder.SampleRate];
        var r1 = await stt.TranscribeAsync(silence);
        Console.WriteLine($"[STT] 1回目(Cold): Runtime={r1.RuntimeBackend}, Elapsed={r1.Elapsed.TotalMilliseconds:F0} ms, Text=\"{r1.Text}\"");
        var r2 = await stt.TranscribeAsync(silence);
        Console.WriteLine($"[STT] 2回目(Warm): Runtime={r2.RuntimeBackend}, Elapsed={r2.Elapsed.TotalMilliseconds:F0} ms, Text=\"{r2.Text}\"");
    }

    public static async Task RunSttTestAsync(AppConfig config, double? fixedSeconds)
    {
        Console.WriteLine("[Step 2] マイク → Whisper 音声認識テストを開始します...");
        ListMics();

        using var stt = new WhisperSttEngine(config);
        stt.Initialize();
        await stt.WarmupAsync();

        using var mic = new MicRecorder(config.MicDeviceIndex);

        if (fixedSeconds is double sec && sec > 0)
        {
            Console.WriteLine($"[Mic] {sec:F1} 秒間録音します。話しかけてください...");
            mic.Start();
            await Task.Delay(TimeSpan.FromSeconds(sec));
            var rec = mic.Stop();
            Console.WriteLine($"[Mic] 録音完了: {rec.DurationSeconds:F2} 秒 (RMS={rec.RmsLevel:F4})");
            var res = await stt.TranscribeAsync(rec.Samples);
            Console.WriteLine($"[STT] ({res.Elapsed.TotalMilliseconds:F0} ms / {res.RuntimeBackend}) => {res.Text}");
            return;
        }

        Console.WriteLine("[Step 2] Enter で録音開始、もう一度 Enter で録音停止・認識します（q + Enter で終了）。");
        while (true)
        {
            Console.Write("\n待機中 (Enter=録音開始 / q=終了) > ");
            var line = Console.ReadLine();
            if (line is null || line.Trim().Equals("q", StringComparison.OrdinalIgnoreCase))
                break;

            mic.Start();
            Console.Write("● 録音中... (Enter で停止) > ");
            Console.ReadLine();
            var rec = mic.Stop();
            Console.WriteLine($"[Mic] 録音完了: {rec.DurationSeconds:F2} 秒 (RMS={rec.RmsLevel:F4})");

            if (rec.DurationSeconds < 0.2)
            {
                Console.WriteLine("[STT] 録音が短すぎるためスキップしました。");
                continue;
            }

            var res = await stt.TranscribeAsync(rec.Samples);
            Console.WriteLine($"[STT] ({res.Elapsed.TotalMilliseconds:F0} ms / {res.RuntimeBackend}) => {res.Text}");
        }
    }

    public static async Task RunLlmTestAsync(AppConfig config, string? singlePrompt)
    {
        Console.WriteLine("[Step 3] OpenAI互換 LLM ストリーミングテストを開始します...");
        Console.WriteLine($"[LLM] BaseUrl: {config.LlmBaseUrl}");
        Console.WriteLine($"[LLM] Models : buddy={config.ModelBuddy} / explain={config.ModelExplain}");

        if (string.IsNullOrWhiteSpace(config.ResolveApiKey()))
        {
            Console.WriteLine("[LLM] 注意: llm_api_key / TAJVA_API_KEY / OPENAI_API_KEY が未設定です。");
        }

        using var llm = new OpenAiCompatibleLlmClient(config);
        var history = new ConversationHistory(config.HistoryMaxTurns, config.HistoryPersistPath);
        var mode = DialogueMode.Buddy;

        if (!string.IsNullOrWhiteSpace(singlePrompt))
        {
            await RunSingleLlmTurnAsync(llm, history, mode, singlePrompt);
            return;
        }

        Console.WriteLine("[Step 3] メッセージを入力してください（/mode 切替, /clear 履歴消去, /quit 終了）。");
        while (true)
        {
            Console.Write($"\n[{mode}] You > ");
            var input = Console.ReadLine();
            if (input is null || input.Trim().Equals("/quit", StringComparison.OrdinalIgnoreCase))
                break;

            if (input.Trim().Equals("/mode", StringComparison.OrdinalIgnoreCase))
            {
                mode = mode == DialogueMode.Buddy ? DialogueMode.Explain : DialogueMode.Buddy;
                Console.WriteLine($"[Mode] {mode} に切り替えました（model={llm.GetModelForMode(mode)}）。");
                continue;
            }

            if (input.Trim().Equals("/clear", StringComparison.OrdinalIgnoreCase))
            {
                history.Clear();
                Console.WriteLine("[History] 会話履歴をクリアしました。");
                continue;
            }

            if (string.IsNullOrWhiteSpace(input)) continue;

            await RunSingleLlmTurnAsync(llm, history, mode, input.Trim());
        }
    }

    private static async Task RunSingleLlmTurnAsync(
        OpenAiCompatibleLlmClient llm,
        ConversationHistory history,
        DialogueMode mode,
        string prompt)
    {
        var sw = Stopwatch.StartNew();
        var full = new StringBuilder();
        int index = 0;

        await foreach (var sentence in llm.StreamSentencesAsync(prompt, history.GetRecentMessages(), mode))
        {
            index++;
            Console.WriteLine($"[AI #{index} +{sw.ElapsedMilliseconds}ms] {sentence}");
            if (full.Length > 0) full.Append(' ');
            full.Append(sentence);
        }

        history.AddTurn(prompt, full.ToString());
        Console.WriteLine($"[LLM] 完了 ({sw.ElapsedMilliseconds} ms, {index}文, 履歴件数={history.Count})");
    }

    public static async Task RunLlmMockSelfTestAsync(AppConfig config)
    {
        Console.WriteLine("[Step 3] ローカル SSE モックによる OpenAI互換ストリーム＆文分割検証を実行します...");

        var mockHandler = new MockSseHttpMessageHandler(
        [
            "うん、",
            "RTX 3070 なら",
            " **Vulkan** で",
            "快適に動くよ。",
            "1文目が終わった瞬間に",
            "もう次の処理へ流せるんだ！",
            "\n- 記号も自動で",
            "きれいになるよ。"
        ]);

        using var http = new HttpClient(mockHandler);
        var mockConfig = new AppConfig
        {
            LlmBaseUrl = "http://mock.local/v1",
            LlmApiKey = "test-key",
            ModelBuddy = config.ModelBuddy,
            ModelExplain = config.ModelExplain
        };

        using var llm = new OpenAiCompatibleLlmClient(mockConfig, http);
        var history = new ConversationHistory(maxTurns: 2);

        var sw = Stopwatch.StartNew();
        var received = new List<string>();
        await foreach (var sentence in llm.StreamSentencesAsync("テストして", history.GetRecentMessages(), DialogueMode.Buddy))
        {
            received.Add(sentence);
            Console.WriteLine($"[MockStream #{received.Count} +{sw.ElapsedMilliseconds}ms] {sentence}");
        }

        history.AddTurn("テストして", string.Join(" ", received));
        history.AddTurn("2ターン目", "返答2");
        history.AddTurn("3ターン目", "返答3");
        var recent = history.GetRecentMessages();

        bool pass = received.Count == 3
            && !received.Any(s => s.Contains("**") || s.StartsWith("- "))
            && recent.Count == 4
            && mockHandler.CapturedModel == config.ModelBuddy;

        Console.WriteLine($"[Step 3 Mock] 検証結果: {(pass ? "PASS" : "FAIL")} (文数={received.Count}, 直近履歴={recent.Count}件, Model={mockHandler.CapturedModel})");
        if (!pass) Environment.ExitCode = 1;
    }

    public static async Task RunSingleVoiceTurnTestAsync(AppConfig config)
    {
        Console.WriteLine("[Step 4] 1ターン音声対話テスト（マイク → Whisper → LLM → CeVIO）を開始します...");
        using var tts = new CeVioTtsEngine(config);
        using var stt = new WhisperSttEngine(config);
        using var mic = new MicRecorder(config.MicDeviceIndex);
        using var llm = new OpenAiCompatibleLlmClient(config);
        var history = new ConversationHistory(config.HistoryMaxTurns, config.HistoryPersistPath);

        await tts.InitializeAsync();
        stt.Initialize();
        await stt.WarmupAsync();

        using var orchestrator = new DialogueOrchestrator(config, mic, stt, llm, tts, history);
        await orchestrator.InitializeComponentsAsync();

        Console.Write("\nEnter で録音開始 > ");
        Console.ReadLine();
        mic.Start();
        Console.Write("● 録音中... (Enter で停止) > ");
        Console.ReadLine();
        var rec = mic.Stop();
        Console.WriteLine($"[Mic] {rec.DurationSeconds:F2} 秒 (RMS={rec.RmsLevel:F4})");

        var sttRes = await stt.TranscribeAsync(rec.Samples);
        Console.WriteLine($"[You] ({sttRes.Elapsed.TotalMilliseconds:F0} ms) {sttRes.Text}");
        if (string.IsNullOrWhiteSpace(sttRes.Text))
        {
            Console.WriteLine("[Step 4] 認識テキストが空だったため終了します。");
            return;
        }

        await orchestrator.ProcessTextTurnAndWaitAsync(sttRes.Text);
    }

    public static async Task RunBudgetAndReplayTestAsync(AppConfig config)
    {
        Console.WriteLine("[Step 5] GetTextDuration 予算制御＆続き保持テスト（CeVIO 実機）を開始します...");
        using var tts = new CeVioTtsEngine(config);
        using var mic = new MicRecorder(config.MicDeviceIndex);
        using var llm = new OpenAiCompatibleLlmClient(config);
        var history = new ConversationHistory(config.HistoryMaxTurns);

        await tts.InitializeAsync();
        var components = await tts.GetComponentNamesAsync();
        Console.WriteLine($"[CeVIO] Cast={tts.CurrentCast}, Emotions=[{string.Join(", ", components)}]");

        using var orchestrator = new DialogueOrchestrator(config, mic, null, llm, tts, history);
        await orchestrator.InitializeComponentsAsync();

        string[] testSentences =
        [
            "うん、予算制御のテストを始めるよ。",
            "二文目は予算を超える予定だから、ここは話さずにメモリに保持されるはずだよ。",
            "三文目も同じく続きバッファに入って、再開時に話されるよ。"
        ];

        var summary = await orchestrator.SpeakStreamWithBudgetAsync(
            YieldWithDelayAsync(testSentences, 150),
            budgetSeconds: 5.0,
            CancellationToken.None);

        bool passBudget = summary.SpokenSentenceCount == 1
            && summary.WasTruncatedByBudget
            && summary.BufferedContinuationCount == 2
            && summary.SpokenSeconds <= 5.0
            && orchestrator.PendingContinuationCount == 2;

        Console.WriteLine($"[Step 5 予算チェック] {(passBudget ? "PASS" : "FAIL")} (発話={summary.SpokenSentenceCount}文/{summary.SpokenSeconds:F2}s, 保留={summary.BufferedContinuationCount}文)");

        Console.WriteLine("[Step 5] 続きの再開（ReplayContinuation）を実行します...");
        await orchestrator.ReplayContinuationAsync();
        await Task.Delay(TimeSpan.FromSeconds(10));

        bool passAll = passBudget && orchestrator.PendingContinuationCount == 0;
        Console.WriteLine($"[Step 5 総合結果] {(passAll ? "PASS" : "FAIL")} (残り保留={orchestrator.PendingContinuationCount}文)");
        if (!passAll) Environment.ExitCode = 1;
    }

    public static async Task RunInterruptTestAsync(AppConfig config)
    {
        Console.WriteLine("[Step 6] Stop() 割り込みテスト（CeVIO 実機）を開始します...");
        using var tts = new CeVioTtsEngine(config);
        using var mic = new MicRecorder(config.MicDeviceIndex);
        using var llm = new OpenAiCompatibleLlmClient(config);
        var history = new ConversationHistory(config.HistoryMaxTurns);

        await tts.InitializeAsync();
        using var orchestrator = new DialogueOrchestrator(config, mic, null, llm, tts, history);
        await orchestrator.InitializeComponentsAsync();

        string[] longStream =
        [
            "これは長い発話のテストだよ。途中で新しい発話が来たらすぐに止まって、新しい方だけを優先して話すことを確認するよ。",
            "二文目まで到達したら割り込み失敗になるはずだよ。"
        ];

        using var cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();

        var interruptTask = Task.Run(async () =>
        {
            await Task.Delay(1500);
            Console.WriteLine($"[Interrupt +{sw.ElapsedMilliseconds}ms] 新しい発話が発生 → Stop() で即中断します！");
            cts.Cancel();
            await tts.StopAsync();
        });

        var firstSummary = await orchestrator.SpeakStreamWithBudgetAsync(
            YieldWithDelayAsync(longStream, 50),
            budgetSeconds: 30.0,
            cts.Token);

        await interruptTask;
        long stopElapsed = sw.ElapsedMilliseconds;
        Console.WriteLine($"[Interrupt] 旧発話終了 ({stopElapsed} ms, WasInterrupted={firstSummary.WasInterrupted})");

        bool okNew = await tts.SpeakAndWaitAsync("うん、割り込み成功だよ！新しい発話を優先したよ。");
        bool pass = firstSummary.WasInterrupted && stopElapsed < 4000 && okNew;

        Console.WriteLine($"[Step 6 総合結果] {(pass ? "PASS" : "FAIL")} (中断まで={stopElapsed}ms, 新発話={okNew})");
        if (!pass) Environment.ExitCode = 1;
    }

    public static async Task RunModeAndHotkeyTestAsync(AppConfig config, bool requireHook = true)
    {
        Console.WriteLine("[Step 7] モード切替・感情解析・グローバルホットキー検証を実行します...");

        var (p1Mods, p1Vk) = GlobalHotkeyManager.ParseHotkey("LCtrl+F1");
        var (p2Mods, p2Vk) = GlobalHotkeyManager.ParseHotkey("LShift+CapsLock");
        var (p3Mods, p3Vk) = GlobalHotkeyManager.ParseHotkey("LCtrl+NonConvert");
        bool parseOk = p1Mods == KeyModifiers.LCtrl && p1Vk == 0x70
            && p2Mods == KeyModifiers.LShift && p2Vk == 0x14
            && p3Mods == KeyModifiers.LCtrl && p3Vk == 0x1D;

        using var hotkeys = new GlobalHotkeyManager(config.SuppressHotkeyKey);
        hotkeys.RegisterBinding(HotkeyAction.Record, config.HotkeyRecord);
        hotkeys.RegisterBinding(HotkeyAction.ModeToggle, config.HotkeyMode);
        hotkeys.RegisterBinding(HotkeyAction.ReplayContinuation, config.HotkeyReplay);
        if (requireHook)
        {
            hotkeys.Start();
        }

        using var tts = new CeVioTtsEngine(config);
        using var mic = new MicRecorder(config.MicDeviceIndex);
        using var llm = new OpenAiCompatibleLlmClient(config);
        var history = new ConversationHistory(config.HistoryMaxTurns);
        using var orchestrator = new DialogueOrchestrator(config, mic, null, llm, tts, history);

        bool initialBuddy = orchestrator.CurrentMode == DialogueMode.Buddy
            && Math.Abs(orchestrator.CurrentBudgetSeconds - config.BudgetBuddy) < 0.01;

        await orchestrator.ToggleModeAsync(speakAnnouncement: false);
        bool switchedExplain = orchestrator.CurrentMode == DialogueMode.Explain
            && Math.Abs(orchestrator.CurrentBudgetSeconds - config.BudgetExplain) < 0.01;

        await orchestrator.ToggleModeAsync(speakAnnouncement: false);
        bool switchedBackBuddy = orchestrator.CurrentMode == DialogueMode.Buddy;

        var enEmotions = EmotionAnalyzer.Analyze("やった！最高だね！", ["Fine=50", "Normal=50", "Angry=0", "Sad=0"]);
        var jpEmotions = EmotionAnalyzer.Analyze("ごめん、ちょっと難しいかも。", ["元気=50", "普通=50", "怒り=0", "哀しみ=0"]);
        bool emotionOk = enEmotions.TryGetValue("Fine", out var fineVal) && fineVal >= 70
            && jpEmotions.TryGetValue("哀しみ", out var sadVal) && sadVal >= 60;

        bool hookOk = !requireHook || (hotkeys.IsHookActive && hotkeys.RegisteredCount == 3);
        bool pass = initialBuddy && switchedExplain && switchedBackBuddy && emotionOk && parseOk && hookOk;
        Console.WriteLine($"[Step 7 総合結果] {(pass ? "PASS" : "FAIL")} (hook={hotkeys.IsHookActive}, hotkeys={hotkeys.RegisteredCount}/3, parse={parseOk}, buddy→explain→buddy={initialBuddy && switchedExplain && switchedBackBuddy}, emotion={emotionOk})");
        if (!pass) Environment.ExitCode = 1;
    }

    private static async IAsyncEnumerable<string> YieldWithDelayAsync(
        IEnumerable<string> items,
        int delayMs,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var item in items)
        {
            await Task.Delay(delayMs, ct);
            yield return item;
        }
    }

    private sealed class MockSseHttpMessageHandler(string[] chunks) : HttpMessageHandler
    {
        public string CapturedModel { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var reqBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(reqBody);
            CapturedModel = doc.RootElement.GetProperty("model").GetString() ?? "";

            var pipe = new System.IO.Pipelines.Pipe();
            _ = Task.Run(async () =>
            {
                await using var writer = new StreamWriter(pipe.Writer.AsStream(), Encoding.UTF8, leaveOpen: false);
                foreach (var chunk in chunks)
                {
                    await Task.Delay(80, cancellationToken);
                    var sseObj = new
                    {
                        choices = new[] { new { delta = new { content = chunk } } }
                    };
                    await writer.WriteLineAsync($"data: {JsonSerializer.Serialize(sseObj)}");
                    await writer.WriteLineAsync();
                    await writer.FlushAsync(cancellationToken);
                }
                await writer.WriteLineAsync("data: [DONE]");
                await writer.WriteLineAsync();
                await writer.FlushAsync(cancellationToken);
            }, cancellationToken);

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(pipe.Reader.AsStream())
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return resp;
        }
    }
}
