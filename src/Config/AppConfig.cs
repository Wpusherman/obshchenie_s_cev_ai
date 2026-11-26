using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tajva.Config;

public sealed class AppConfig
{
    [JsonPropertyName("cast")]
    public string Cast { get; set; } = "IA";

    [JsonPropertyName("volume")]
    public uint Volume { get; set; } = 50;

    [JsonPropertyName("speed")]
    public uint Speed { get; set; } = 50;

    [JsonPropertyName("tone")]
    public uint Tone { get; set; } = 50;

    [JsonPropertyName("tone_scale")]
    public uint ToneScale { get; set; } = 50;

    [JsonPropertyName("alpha")]
    public uint Alpha { get; set; } = 50;

    [JsonPropertyName("budget_buddy")]
    public double BudgetBuddy { get; set; } = 25.0;

    [JsonPropertyName("budget_explain")]
    public double BudgetExplain { get; set; } = 60.0;

    [JsonPropertyName("model_buddy")]
    public string ModelBuddy { get; set; } = "gpt-4o-mini";

    [JsonPropertyName("model_explain")]
    public string ModelExplain { get; set; } = "gpt-4o";

    [JsonPropertyName("llm_base_url")]
    public string LlmBaseUrl { get; set; } = "https://api.openai.com/v1";

    [JsonPropertyName("llm_api_key")]
    public string LlmApiKey { get; set; } = "";

    [JsonPropertyName("hotkey_record")]
    public string HotkeyRecord { get; set; } = "LCtrl+NonConvert";

    [JsonPropertyName("hotkey_mode")]
    public string HotkeyMode { get; set; } = "LCtrl+F2";

    [JsonPropertyName("hotkey_replay")]
    public string HotkeyReplay { get; set; } = "LCtrl+F3";

    [JsonPropertyName("record_mode")]
    public string RecordMode { get; set; } = "ptt";

    [JsonPropertyName("suppress_hotkey_key")]
    public bool SuppressHotkeyKey { get; set; } = true;

    [JsonPropertyName("history_max_turns")]
    public int HistoryMaxTurns { get; set; } = 10;

    [JsonPropertyName("history_persist_path")]
    public string HistoryPersistPath { get; set; } = "";

    [JsonPropertyName("stt_model_path")]
    public string SttModelPath { get; set; } = "models/ggml-large-v3-turbo-q8_0.bin";

    [JsonPropertyName("stt_language")]
    public string SttLanguage { get; set; } = "ja";

    [JsonPropertyName("stt_use_gpu")]
    public bool SttUseGpu { get; set; } = true;

    [JsonPropertyName("stt_gpu_device")]
    public int SttGpuDevice { get; set; } = 0;

    [JsonPropertyName("mic_device_index")]
    public int MicDeviceIndex { get; set; } = -1;

    [JsonPropertyName("emotion_enabled")]
    public bool EmotionEnabled { get; set; } = true;

    [JsonIgnore]
    public string LoadedFromPath { get; private set; } = "";

    public string ResolveApiKey()
    {
        if (!string.IsNullOrWhiteSpace(LlmApiKey))
            return LlmApiKey.Trim();

        return Environment.GetEnvironmentVariable("TAJVA_API_KEY")
            ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY")
            ?? "";
    }

    /// <summary>
    /// 相対パスを「カレントディレクトリ → 実行ファイルのあるフォルダ」の順で解決する。
    /// </summary>
    public static string ResolveAppPath(string relativeOrFullPath, bool preferExisting = true)
    {
        if (string.IsNullOrWhiteSpace(relativeOrFullPath))
            return "";

        if (Path.IsPathRooted(relativeOrFullPath))
            return relativeOrFullPath;

        string cwdPath = Path.GetFullPath(relativeOrFullPath);
        string exePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, relativeOrFullPath));

        if (preferExisting)
        {
            if (File.Exists(cwdPath) || Directory.Exists(cwdPath))
                return cwdPath;
            if (File.Exists(exePath) || Directory.Exists(exePath))
                return exePath;
        }

        // 配布ZIPから直接 Tajva.exe をダブルクリック起動した場合は exe 横を基準にする
        bool runningFromDevBin = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase);

        return runningFromDevBin ? cwdPath : exePath;
    }

    public static AppConfig Load(string fileName = "config.json")
    {
        string resolvedPath = ResolveAppPath(fileName, preferExisting: true);

        if (!File.Exists(resolvedPath))
        {
            string examplePath = ResolveAppPath("config.example.json", preferExisting: true);
            if (File.Exists(examplePath))
            {
                try
                {
                    File.Copy(examplePath, resolvedPath, overwrite: false);
                    Console.WriteLine($"[Config] 初回起動のため '{resolvedPath}' をひな形から自動作成しました。");
                    Console.WriteLine("[Config] llm_base_url / llm_api_key / cast を必要に応じて編集してください。");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Config] config.json の自動生成に失敗しました: {ex.Message}");
                }
            }
            else
            {
                Console.WriteLine($"[Config] '{fileName}' が見つからないためデフォルト設定を使用します。");
                return new AppConfig();
            }
        }

        var json = File.ReadAllText(resolvedPath);
        var options = new JsonSerializerOptions
        {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            PropertyNameCaseInsensitive = true
        };

        var config = JsonSerializer.Deserialize<AppConfig>(json, options) ?? new AppConfig();
        config.LoadedFromPath = resolvedPath;
        return config;
    }
}
