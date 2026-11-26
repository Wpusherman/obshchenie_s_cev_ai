using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tajva.Config;

namespace Tajva.Llm;

/// <summary>
/// OpenAI 互換エンドポイント（/chat/completions）の SSE ストリーミングクライアント。
/// トークン単位のストリームを受信し、文単位で IAsyncEnumerable として逐次返す。
/// </summary>
public sealed class OpenAiCompatibleLlmClient : IDisposable
{
    private readonly AppConfig _config;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public OpenAiCompatibleLlmClient(AppConfig config, HttpClient? httpClient = null)
    {
        _config = config;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(120)
            };
            _ownsHttp = true;
        }
    }

    public string GetModelForMode(DialogueMode mode) => mode switch
    {
        DialogueMode.Buddy => _config.ModelBuddy,
        DialogueMode.Explain => _config.ModelExplain,
        _ => _config.ModelBuddy
    };

    /// <summary>
    /// OpenAI 互換 API にストリーミングリクエストを送り、確定した文から順次 yield する。
    /// </summary>
    public async IAsyncEnumerable<string> StreamSentencesAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        DialogueMode mode,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var splitter = new SentenceStreamSplitter();

        await foreach (var delta in StreamTokensAsync(userMessage, history, mode, ct))
        {
            foreach (var sentence in splitter.Append(delta))
            {
                yield return sentence;
            }
        }

        var tail = splitter.Flush();
        if (!string.IsNullOrWhiteSpace(tail))
        {
            yield return tail;
        }
    }

    /// <summary>
    /// SSE ストリームからデルタ文字列を逐次返す。
    /// </summary>
    public async IAsyncEnumerable<string> StreamTokensAsync(
        string userMessage,
        IReadOnlyList<ChatMessage> history,
        DialogueMode mode,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        string baseUrl = (_config.LlmBaseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("config.json の llm_base_url が設定されていません。");
        }

        string endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";

        string apiKey = _config.ResolveApiKey();
        string model = GetModelForMode(mode);

        var messages = new List<ChatMessage>(history.Count + 2)
        {
            new("system", DialoguePrompts.GetSystemPrompt(mode))
        };
        messages.AddRange(history);
        messages.Add(new ChatMessage("user", userMessage));

        var payload = new ChatCompletionRequest
        {
            Model = model,
            Stream = true,
            Messages = messages
        };

        string bodyJson = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            string errBody = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"LLM API エラー (HTTP {(int)response.StatusCode} {response.StatusCode}): {errBody}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line is null) break;

            if (line.Length == 0 || line.StartsWith(':'))
                continue;

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;

            string data = line.Length > 5 ? line[5..].Trim() : "";
            if (string.IsNullOrEmpty(data))
                continue;

            if (data == "[DONE]")
                break;

            string? delta = ExtractDeltaContent(data);
            if (!string.IsNullOrEmpty(delta))
            {
                yield return delta;
            }
        }
    }

    private static string? ExtractDeltaContent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return null;

            var first = choices[0];
            if (first.TryGetProperty("delta", out var delta)
                && delta.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String)
            {
                return content.GetString();
            }

            // 非ストリーム形式や一部互換実装へのフォールバック
            if (first.TryGetProperty("message", out var msg)
                && msg.TryGetProperty("content", out var msgContent)
                && msgContent.ValueKind == JsonValueKind.String)
            {
                return msgContent.GetString();
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private sealed class ChatCompletionRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; init; } = "";

        [JsonPropertyName("stream")]
        public bool Stream { get; init; } = true;

        [JsonPropertyName("messages")]
        public List<ChatMessage> Messages { get; init; } = new();
    }
}
