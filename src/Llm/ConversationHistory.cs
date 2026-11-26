using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tajva.Llm;

public sealed record ChatMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);

/// <summary>
/// 外部UIに依存しない自前の会話履歴管理。
/// 直近 N ターンのみ送信し、設定されていれば JSON へ永続化する。
/// </summary>
public sealed class ConversationHistory
{
    private readonly List<ChatMessage> _messages = new();
    private readonly object _lock = new();
    private readonly int _maxTurns;
    private readonly string _persistPath;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public ConversationHistory(int maxTurns, string persistPath = "")
    {
        _maxTurns = Math.Max(1, maxTurns);
        _persistPath = persistPath?.Trim() ?? "";
        LoadIfExists();
    }

    public int Count
    {
        get { lock (_lock) return _messages.Count; }
    }

    public IReadOnlyList<ChatMessage> GetRecentMessages()
    {
        lock (_lock)
        {
            int maxMessages = _maxTurns * 2;
            if (_messages.Count <= maxMessages)
            {
                return _messages.ToArray();
            }
            return _messages.Skip(_messages.Count - maxMessages).ToArray();
        }
    }

    public void AddTurn(string userText, string assistantText)
    {
        if (string.IsNullOrWhiteSpace(userText)) return;

        lock (_lock)
        {
            _messages.Add(new ChatMessage("user", userText.Trim()));
            if (!string.IsNullOrWhiteSpace(assistantText))
            {
                _messages.Add(new ChatMessage("assistant", assistantText.Trim()));
            }
            SaveIfEnabled();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _messages.Clear();
            SaveIfEnabled();
        }
    }

    private void LoadIfExists()
    {
        if (string.IsNullOrWhiteSpace(_persistPath) || !File.Exists(_persistPath))
            return;

        try
        {
            var json = File.ReadAllText(_persistPath);
            var loaded = JsonSerializer.Deserialize<List<ChatMessage>>(json);
            if (loaded is not null)
            {
                _messages.AddRange(loaded);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[History] 履歴の読み込みに失敗しました ({_persistPath}): {ex.Message}");
        }
    }

    private void SaveIfEnabled()
    {
        if (string.IsNullOrWhiteSpace(_persistPath)) return;

        try
        {
            var dir = Path.GetDirectoryName(_persistPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.Serialize(_messages, JsonOptions);
            File.WriteAllText(_persistPath, json);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[History] 履歴の保存に失敗しました ({_persistPath}): {ex.Message}");
        }
    }
}
