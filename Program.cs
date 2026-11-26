using System.Reflection;
using System.Text;
using Tajva.Audio;
using Tajva.Config;
using Tajva.Dialogue;
using Tajva.Input;
using Tajva.Llm;
using Tajva.Stt;
using Tajva.Testing;
using Tajva.Tts;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

var config = AppConfig.Load("config.json");

if (args.Length > 0)
{
    switch (args[0].ToLowerInvariant())
    {
        case "--help":
        case "-h":
            PrintUsage();
            return;

        case "--version":
        case "-v":
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            Console.WriteLine($"Tajva v{ver?.Major ?? 0}.{ver?.Minor ?? 1}.{ver?.Build ?? 0}");
            return;

        case "--download-model":
            bool force = args.Any(a => a.Equals("--force", StringComparison.OrdinalIgnoreCase));
            await ModelDownloader.DownloadIfMissingAsync(config, force);
            return;

        case "--test-cevio":
            var sampleText = args.Length > 1
                ? string.Join(" ", args.Skip(1))
                : "うん、こんにちは。チェビオの直接再生テストだよ。ファイルは作らずにしゃべってるよ。";
            await SelfTests.RunCeVioTestAsync(config, sampleText);
            return;

        case "--list-mics":
            SelfTests.ListMics();
            return;

        case "--test-stt":
            double? fixedSeconds = args.Length > 1 && double.TryParse(args[1], out var s) ? s : null;
            await SelfTests.RunSttTestAsync(config, fixedSeconds);
            return;

        case "--test-stt-self":
            await SelfTests.RunSttSelfTestAsync(config);
            return;

        case "--test-llm":
            var prompt = args.Length > 1 ? string.Join(" ", args.Skip(1)) : null;
            await SelfTests.RunLlmTestAsync(config, prompt);
            return;

        case "--test-llm-mock":
            await SelfTests.RunLlmMockSelfTestAsync(config);
            return;

        case "--test-turn":
            await SelfTests.RunSingleVoiceTurnTestAsync(config);
            return;

        case "--test-budget":
            await SelfTests.RunBudgetAndReplayTestAsync(config);
            return;

        case "--test-interrupt":
            await SelfTests.RunInterruptTestAsync(config);
            return;

        case "--test-mode-hotkey":
            bool skipHook = args.Any(a => a.Equals("--ci", StringComparison.OrdinalIgnoreCase));
            await SelfTests.RunModeAndHotkeyTestAsync(config, requireHook: !skipHook);
            return;

        case "--text-mode":
            await RunTextVoiceDialogueAsync(config);
            return;

        default:
            Console.WriteLine($"不明なオプションです: {args[0]}");
            PrintUsage();
            Environment.ExitCode = 1;
            return;
    }
}

await RunHeadlessDaemonAsync(config);

static void PrintUsage()
{
    Console.WriteLine("Tajva - 完全ヘッドレス音声対話クライアント (Windows / CeVIO AI)");
    Console.WriteLine();
    Console.WriteLine("通常起動（常駐・Push-to-Talk グローバルホットキー駆動）:");
    Console.WriteLine("  Tajva.exe");
    Console.WriteLine();
    Console.WriteLine("セットアップ / 補助:");
    Console.WriteLine("  --download-model [--force]  Whisper モデル (ggml-large-v3-turbo-q8_0.bin) を取得");
    Console.WriteLine("  --list-mics                 利用可能なマイク一覧を表示");
    Console.WriteLine("  --text-mode                 マイク不要・テキスト入力 → LLM → CeVIO 発話モード");
    Console.WriteLine("  --version                   バージョン表示");
    Console.WriteLine();
    Console.WriteLine("段階別テストコマンド:");
    Console.WriteLine("  --test-cevio [テキスト]     ステップ1: CeVIO COM Speak() 疎通確認（wav非生成）");
    Console.WriteLine("  --test-stt [秒数]           ステップ2: マイク録音 → Whisper GPU 音声認識テスト");
    Console.WriteLine("  --test-stt-self             ステップ2: モデルロード＆GPU推論スモークテスト");
    Console.WriteLine("  --test-llm [プロンプト]     ステップ3: テキスト → LLM 文単位ストリーム表示テスト");
    Console.WriteLine("  --test-llm-mock             ステップ3: ローカルSSEモックによるストリーム分割検証");
    Console.WriteLine("  --test-turn                 ステップ4: マイク → STT → LLM → CeVIO 1ターン対話テスト");
    Console.WriteLine("  --test-budget               ステップ5: GetTextDuration 予算制御＆続き再生テスト");
    Console.WriteLine("  --test-interrupt            ステップ6: Stop() 割り込み優先テスト");
    Console.WriteLine("  --test-mode-hotkey [--ci]   ステップ7: モード切替・感情解析・ホットキー検証");
}

static async Task RunHeadlessDaemonAsync(AppConfig config)
{
    var ver = Assembly.GetExecutingAssembly().GetName().Version;
    Console.WriteLine("================================================");
    Console.WriteLine($" Tajva v{ver?.Major ?? 0}.{ver?.Minor ?? 1}.{ver?.Build ?? 0} - Headless Voice Dialogue Client");
    Console.WriteLine("================================================");

    // モデル未配置なら初回自動ダウンロード
    string modelPath = AppConfig.ResolveAppPath(config.SttModelPath, preferExisting: true);
    if (!File.Exists(modelPath))
    {
        Console.WriteLine($"[Init] Whisper モデルが見つかりません: {modelPath}");
        await ModelDownloader.DownloadIfMissingAsync(config);
    }

    using var tts = new CeVioTtsEngine(config);
    using var stt = new WhisperSttEngine(config);
    using var mic = new MicRecorder(config.MicDeviceIndex);
    using var llm = new OpenAiCompatibleLlmClient(config);
    var history = new ConversationHistory(
        config.HistoryMaxTurns,
        string.IsNullOrWhiteSpace(config.HistoryPersistPath)
            ? ""
            : AppConfig.ResolveAppPath(config.HistoryPersistPath, preferExisting: false));

    var shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        Console.WriteLine("\n[System] 終了シグナルを受信しました。CeVIO を終了しています...");
        shutdownTcs.TrySetResult();
    };

    Console.WriteLine("[Init 1/4] CeVIO AI を常駐起動中 (StartHost(false))...");
    await tts.InitializeAsync();
    var components = await tts.GetComponentNamesAsync();
    Console.WriteLine($"[CeVIO] Version={tts.HostVersion}, Cast={tts.CurrentCast}, Emotions=[{string.Join(", ", components)}]");

    Console.WriteLine("[Init 2/4] Whisper GPU モデルを読み込み＆ウォームアップ中...");
    stt.Initialize();
    await stt.WarmupAsync();

    Console.WriteLine("[Init 3/4] 対話パイプラインを初期化中...");
    using var orchestrator = new DialogueOrchestrator(config, mic, stt, llm, tts, history);
    await orchestrator.InitializeComponentsAsync();

    Console.WriteLine("[Init 4/4] グローバルホットキー (WH_KEYBOARD_LL) を登録中...");
    using var hotkeys = new GlobalHotkeyManager(config.SuppressHotkeyKey);
    hotkeys.RegisterBinding(HotkeyAction.Record, config.HotkeyRecord);
    hotkeys.RegisterBinding(HotkeyAction.ModeToggle, config.HotkeyMode);
    hotkeys.RegisterBinding(HotkeyAction.ReplayContinuation, config.HotkeyReplay);

    bool isPtt = config.RecordMode.Equals("ptt", StringComparison.OrdinalIgnoreCase);

    hotkeys.HotkeyDown += action =>
    {
        _ = Task.Run(async () =>
        {
            try
            {
                switch (action)
                {
                    case HotkeyAction.Record:
                        if (isPtt)
                            await orchestrator.StartRecordingAsync();
                        else
                            await orchestrator.ToggleRecordingAsync();
                        break;
                    case HotkeyAction.ModeToggle:
                        await orchestrator.ToggleModeAsync(speakAnnouncement: true);
                        break;
                    case HotkeyAction.ReplayContinuation:
                        await orchestrator.ReplayContinuationAsync();
                        break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HotkeyDown Error] {action}: {ex.Message}");
            }
        });
    };

    if (isPtt)
    {
        hotkeys.HotkeyUp += action =>
        {
            if (action != HotkeyAction.Record) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await orchestrator.StopRecordingAndProcessAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[HotkeyUp Error] {action}: {ex.Message}");
                }
            });
        };
    }

    hotkeys.Start();

    Console.WriteLine();
    Console.WriteLine("[Ready] 待機中（画面を見ずにホットキーで操作できます / Ctrl+C で終了）");
    string recDesc = isPtt ? "押している間だけ録音 (Push-to-Talk)" : "押すたびに録音開始/停止 (Toggle)";
    Console.WriteLine($"  録音          : {config.HotkeyRecord} — {recDesc}");
    Console.WriteLine($"  モード切替    : {config.HotkeyMode} (現在: {orchestrator.CurrentMode}, buddy={config.BudgetBuddy}s / explain={config.BudgetExplain}s)");
    Console.WriteLine($"  続きを再開    : {config.HotkeyReplay}");
    Console.WriteLine($"  LLM接続先     : {config.LlmBaseUrl} (buddy={config.ModelBuddy} / explain={config.ModelExplain})");
    if (string.IsNullOrWhiteSpace(config.ResolveApiKey()))
    {
        Console.WriteLine($"  [警告] llm_api_key / TAJVA_API_KEY が未設定です。{config.LoadedFromPath} に設定してください。");
    }

    await shutdownTcs.Task;
    await orchestrator.InterruptAsync();
    Console.WriteLine("[System] 正常終了しました。");
}

static async Task RunTextVoiceDialogueAsync(AppConfig config)
{
    Console.WriteLine("[Text-Voice Mode] テキスト入力 → LLM → CeVIO 発話モードを起動します...");
    using var tts = new CeVioTtsEngine(config);
    using var mic = new MicRecorder(config.MicDeviceIndex);
    using var llm = new OpenAiCompatibleLlmClient(config);
    var history = new ConversationHistory(
        config.HistoryMaxTurns,
        string.IsNullOrWhiteSpace(config.HistoryPersistPath)
            ? ""
            : AppConfig.ResolveAppPath(config.HistoryPersistPath, preferExisting: false));

    await tts.InitializeAsync();
    using var orchestrator = new DialogueOrchestrator(config, mic, null, llm, tts, history);
    await orchestrator.InitializeComponentsAsync();

    Console.WriteLine($"[Ready] Cast={tts.CurrentCast} | /mode 切替, /replay 続き再生, /stop 停止, /clear 履歴消去, /quit 終了");

    while (true)
    {
        Console.Write($"\n[{orchestrator.CurrentMode}] You > ");
        var line = Console.ReadLine();
        if (line is null || line.Trim().Equals("/quit", StringComparison.OrdinalIgnoreCase))
            break;

        var cmd = line.Trim();
        if (cmd.Length == 0) continue;

        if (cmd.Equals("/mode", StringComparison.OrdinalIgnoreCase))
        {
            await orchestrator.ToggleModeAsync(speakAnnouncement: true);
            continue;
        }
        if (cmd.Equals("/replay", StringComparison.OrdinalIgnoreCase))
        {
            await orchestrator.ReplayContinuationAsync();
            continue;
        }
        if (cmd.Equals("/stop", StringComparison.OrdinalIgnoreCase))
        {
            await orchestrator.InterruptAsync();
            Console.WriteLine("[CeVIO] 停止しました。");
            continue;
        }
        if (cmd.Equals("/clear", StringComparison.OrdinalIgnoreCase))
        {
            history.Clear();
            Console.WriteLine("[History] 会話履歴を消去しました。");
            continue;
        }

        await orchestrator.ProcessTextTurnAndWaitAsync(cmd);
    }
}
