using Tajva.Config;

namespace Tajva.Stt;

/// <summary>
/// Whisper GGML モデル (ggml-large-v3-turbo-q8_0.bin) を Hugging Face からダウンロードするヘルパー。
/// </summary>
public static class ModelDownloader
{
    public const string DefaultModelUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q8_0.bin?download=true";

    public static async Task<string> DownloadIfMissingAsync(
        AppConfig config,
        bool force = false,
        CancellationToken ct = default)
    {
        string targetPath = AppConfig.ResolveAppPath(config.SttModelPath, preferExisting: true);

        if (!force && File.Exists(targetPath))
        {
            Console.WriteLine($"[Model] 既存のモデルを使用します: {targetPath}");
            return targetPath;
        }

        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = targetPath + ".part";
        Console.WriteLine($"[Model] Whisper モデルをダウンロードします...");
        Console.WriteLine($"  URL : {DefaultModelUrl}");
        Console.WriteLine($"  保存先: {targetPath}");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        using var response = await http.GetAsync(DefaultModelUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using (var output = File.Create(tempPath))
        {
            var buffer = new byte[1024 * 128];
            long downloaded = 0;
            int lastPercent = -1;

            while (true)
            {
                int read = await input.ReadAsync(buffer, ct);
                if (read == 0) break;

                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                downloaded += read;

                if (totalBytes is > 0)
                {
                    int percent = (int)(downloaded * 100 / totalBytes.Value);
                    if (percent != lastPercent && (percent % 5 == 0 || percent == 100))
                    {
                        lastPercent = percent;
                        double dlMb = downloaded / (1024.0 * 1024.0);
                        double totalMb = totalBytes.Value / (1024.0 * 1024.0);
                        Console.Write($"\r[Model] ダウンロード中: {percent,3}% ({dlMb:F1} / {totalMb:F1} MB)");
                    }
                }
            }
        }

        Console.WriteLine();
        if (File.Exists(targetPath))
        {
            File.Delete(targetPath);
        }
        File.Move(tempPath, targetPath);
        Console.WriteLine($"[Model] ダウンロード完了: {targetPath}");
        return targetPath;
    }
}
