namespace Tajva.Tts;

/// <summary>
/// 返答テキストから簡易的に感情を推定し、CeVIO AI の感情コンポーネント値を生成する。
/// キャストごとの日英コンポーネント名（元気/Fine, 普通/Normal, 怒り/Angry, 哀しみ/Sad 等）を吸収する。
/// </summary>
public static class EmotionAnalyzer
{
    private static readonly string[] HappyKeywords =
    [
        "やった", "すごい", "ナイス", "いいね", "最高", "おめでとう", "嬉しい", "うれしい",
        "楽しい", "たのしい", "ありがとう", "バッチリ", "完璧", "成功", "勝った", "よし！"
    ];

    private static readonly string[] AngryKeywords =
    [
        "だめ", "ダメ", "危ない", "あぶない", "気をつけて", "注意", "禁止", "エラー", "失敗", "最悪", "ひどい"
    ];

    private static readonly string[] SadKeywords =
    [
        "残念", "ざんねん", "ごめん", "すみません", "申し訳", "難しい", "つらい", "悲しい", "かなしい", "無理", "わからない"
    ];

    public static Dictionary<string, uint> Analyze(string sentence, IReadOnlyList<string> availableComponentNames)
    {
        var result = new Dictionary<string, uint>();
        if (availableComponentNames.Count == 0 || string.IsNullOrWhiteSpace(sentence))
            return result;

        // デフォルト基準値
        string category = "normal";

        if (ContainsAny(sentence, SadKeywords))
        {
            category = "sad";
        }
        else if (ContainsAny(sentence, AngryKeywords))
        {
            category = "angry";
        }
        else if (ContainsAny(sentence, HappyKeywords) || sentence.Contains('！') || sentence.Contains('!'))
        {
            category = "happy";
        }

        // 各コンポーネントのベースを 0 にし、該当カテゴリに配分
        foreach (var rawName in availableComponentNames)
        {
            string name = rawName.Split('=')[0];
            result[name] = 0;
        }

        switch (category)
        {
            case "happy":
                SetFirstMatching(result, ["元気", "明るい", "Fine", "Bright", "Happy", "High"], 75);
                SetFirstMatching(result, ["普通", "Normal", "Calm"], 25);
                break;

            case "angry":
                SetFirstMatching(result, ["怒り", "Angry", "Strong", "Clear"], 65);
                SetFirstMatching(result, ["普通", "Normal", "Calm"], 35);
                break;

            case "sad":
                SetFirstMatching(result, ["哀しみ", "悲しみ", "Sad", "Gloomy", "Weak", "Dark"], 65);
                SetFirstMatching(result, ["普通", "Normal", "Calm"], 35);
                break;

            default:
                SetFirstMatching(result, ["普通", "Normal", "Calm", "Clear"], 70);
                SetFirstMatching(result, ["元気", "明るい", "Fine", "Bright", "Happy"], 30);
                break;
        }

        // マッチが1つもなかった場合は設定しない（キャストのデフォルト維持）
        if (result.Values.All(v => v == 0))
        {
            result.Clear();
        }

        return result;
    }

    private static bool ContainsAny(string text, string[] keywords)
    {
        foreach (var kw in keywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void SetFirstMatching(Dictionary<string, uint> map, string[] candidates, uint value)
    {
        foreach (var cand in candidates)
        {
            foreach (var key in map.Keys)
            {
                if (key.Equals(cand, StringComparison.OrdinalIgnoreCase))
                {
                    map[key] = value;
                    return;
                }
            }
        }
    }
}
