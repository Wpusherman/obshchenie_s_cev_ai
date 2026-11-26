using System.Text;
using System.Text.RegularExpressions;

namespace Tajva.Llm;

/// <summary>
/// LLM のストリーミングトークンを逐次受け取り、文単位に分割して即時出力する。
/// 全文生成を待たずに CeVIO Speak() へ流すためのバッファ。
/// </summary>
public sealed partial class SentenceStreamSplitter
{
    private readonly StringBuilder _buffer = new();

    private static readonly HashSet<char> SentenceEnders = ['。', '！', '？', '!', '?', '\n'];
    private static readonly HashSet<char> TrailingClosers = ['」', '』', '）', ')', '"', '\'', '！', '？', '!', '?', '。'];

    /// <summary>
    /// 受信したチャンクを追加し、確定した文があれば順次返す。
    /// </summary>
    public IEnumerable<string> Append(string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) yield break;

        _buffer.Append(chunk);

        while (TryExtractSentence(out var sentence))
        {
            var cleaned = SanitizeForSpeech(sentence);
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                yield return cleaned;
            }
        }
    }

    /// <summary>
    /// ストリーム終了時に残っている未確定バッファをすべて返す。
    /// </summary>
    public string? Flush()
    {
        if (_buffer.Length == 0) return null;

        var remaining = _buffer.ToString();
        _buffer.Clear();

        var cleaned = SanitizeForSpeech(remaining);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private bool TryExtractSentence(out string sentence)
    {
        for (int i = 0; i < _buffer.Length; i++)
        {
            char c = _buffer[i];

            if (!SentenceEnders.Contains(c))
            {
                continue;
            }

            // 末尾の閉じ括弧や連続する記号（！？など）を同じ文に含める
            int endIndex = i;
            while (endIndex + 1 < _buffer.Length && TrailingClosers.Contains(_buffer[endIndex + 1]))
            {
                endIndex++;
            }

            // もしバッファ末尾がまだ句読点直後で、次のチャンクに連続記号が来る可能性があっても
            // レイテンシ優先で '。' / '\n' なら即確定。'!' / '?' も即確定して良い。
            int length = endIndex + 1;
            sentence = _buffer.ToString(0, length);
            _buffer.Remove(0, length);
            return true;
        }

        sentence = "";
        return false;
    }

    /// <summary>
    /// 音声読み上げ向けにマークダウン記号や余分な装飾を除去する。
    /// </summary>
    public static string SanitizeForSpeech(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var s = text.Replace("\r", "").Replace("\n", " ");
        // マークダウンの装飾記号を除去（**bold**, `code`, # 見出し, 箇条書き記号など）
        s = MarkdownPrefixRegex().Replace(s, "");
        s = MarkdownSymbolRegex().Replace(s, "");
        s = MultiSpaceRegex().Replace(s, " ");
        return s.Trim();
    }

    [GeneratedRegex(@"^\s*(?:[#>\-\*\+•]+|\d+[\.\)])\s+", RegexOptions.Multiline)]
    private static partial Regex MarkdownPrefixRegex();

    [GeneratedRegex(@"[`*_~|]+")]
    private static partial Regex MarkdownSymbolRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();
}
