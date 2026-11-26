# Общение с CeVIO AI

ゲーム中・勉強中に画面を見ずに AI と音声で対話するための、**完全ヘッドレス・1プロセス完結**の Windows 向け音声対話クライアントです（C# / .NET 8）。

GUI のチャット画面やカーソル入力は一切使わず、グローバルホットキー（Push-to-Talk）だけで **「録音 → ローカルGPU認識 → ストリーミング生成 → CeVIO AI 直接発話」** をリアルタイムに回します。

## 主な特徴

- **完全ヘッドレス & 1プロセス完結**: ウィンドウなし・常駐型。ゲームや作業画面のフォーカスを奪いません。
- **ファイル非生成（ゼロWAV）**: 録音はメモリ上（16kHz PCM）、発話は CeVIO AICOM の `Speak()` 直接再生のみを使用し、`OutputWaveToFile` は使いません。
- **高速ローカル GPU 音声認識**: `Whisper.net` + Vulkan GPU（`ggml-large-v3-turbo-q8_0.bin`）により、RTX 3070 環境でウォーム推論約 **0.4 秒**（追加の CUDA Toolkit 不要）。
- **文単位ストリーミング & 発話予算制御**: OpenAI 互換 API の SSE ストリームから 1 文目が確定した瞬間に発話開始。`GetTextDuration()` で事前に秒数を見積もり、予算超過しそうな文の手前で自動打ち切り。打ち切った続きはメモリに保持し、ホットキーで再開できます。
- **即時割り込み優先**: 発話中・生成中に新しい録音を始めると `Stop()` で即座に停止し、最新の発話を優先します。
- **Push-to-Talk & 左手特化ホットキー**: Win32 低レベルキーボードフック（`WH_KEYBOARD_LL`）により、`LCtrl` / `LShift` を厳密に区別した押しっぱなし録音に対応（既定は `LCtrl+NonConvert`＝左Ctrl＋無変換）。トリガーキーの他アプリへの漏れも抑止します。
- **2モード切替**:
  | モード | 発話予算 | 特徴 | モデル例 |
  |---|---|---|---|
  | `buddy` | 25秒 | 3文以内・あいづち付き・記号禁止・低遅延 | Flash / Haiku / Mini 系 |
  | `explain` | 60秒 | 構造化された丁寧な解説 | 高性能モデル |

## アーキテクチャ

```text
[マイク (NAudio 16kHz メモリ録音)]
        │  Push-to-Talk (WH_KEYBOARD_LL / LCtrl+NonConvert)
        ▼
[ローカル STT (Whisper.net / Vulkan GPU / large-v3-turbo-q8_0)]
        │  認識テキスト (~0.4s)
        ▼
[OpenAI 互換 LLM (SSE ストリーミング / 文単位分割・記号除去)]
        │  1文ずつ Channel 経由で逐次受け渡し
        ▼
[予算制御 (GetTextDuration 事前見積もり / 超過時は続きバッファ保持)]
        │  簡易感情解析 (Bright/Normal/Strong/Dark 等)
        ▼
[CeVIO AI COM (Talker2V40.Speak() 直接再生 / Stop() 即時割り込み)]
```

## 動作要件

- **OS**: Windows 10 / 11 (64-bit / x64)
- **TTS**: **CeVIO AI**（インストール済み・トークボイス導入済みであること）
- **GPU**: Vulkan 対応 GPU 推奨（**NVIDIA / AMD / Intel すべて対応**、CUDA Toolkit 不要）。
  - 既定モデル（`ggml-large-v3-turbo-q8_0.bin`）の VRAM 消費はロード時約 0.9 GB（推論バッファ込みで **約 1.5〜2 GB**）。ゲームと併用する場合は **VRAM 4 GB 以上**を推奨します。
  - GPU 非搭載／Vulkan 非対応／VRAM 不足環境では自動で CPU 推論にフォールバックします（明示的に CPU を使う場合は `stt_use_gpu: false` を設定してください。CPU 専用環境では `ggml-small` 等の軽量モデル推奨）。
- **LLM**: OpenAI 互換 `/chat/completions` エンドポイントと API キー（OpenAI / GenSpark LLM Proxy / OpenRouter / ローカル互換サーバー等）

> **Note**: Releases で配布する ZIP は **Self-Contained（自己完結型）** のため、.NET 8 ランタイムの事前インストールは不要です。

## クイックスタート（GitHub Releases から使う）

1. [Releases](../../releases) から最新の `Tajva-vX.Y.Z-win-x64.zip` をダウンロードし、任意のフォルダに展開します。
2. 同梱の `config.example.json` を `config.json` にコピーし、`llm_base_url`・`llm_api_key`・`model_buddy`・`model_explain`・`cast` を環境に合わせて編集します。
   - API キーは `config.json` に書く代わりに、環境変数 `TAJVA_API_KEY`（または `OPENAI_API_KEY`）で渡すこともできます。
3. `Tajva.exe` を起動します。
   - 初回起動時に `models/ggml-large-v3-turbo-q8_0.bin`（約 834 MB）が未配置であれば自動でダウンロードします（事前に `Tajva.exe --download-model` で取得することも可能です）。
   - CeVIO AI の自動起動と Whisper GPU ウォームアップ（初回約 20 秒）が終わると待機状態になります。
4. **`左Ctrl + 無変換`** を押しながら話しかけ、話し終わったら離すと AI が返答を話し始めます。

## 操作キー（既定値）

| 操作 | 既定キー | 動作 |
|---|---|---|
| **録音（Push-to-Talk）** | `LCtrl+NonConvert`（左Ctrl＋無変換） | 押下時に再生中音声を即 `Stop()` 割り込みして録音開始。離すと認識→生成→発話 |
| **モード切替** | `LCtrl+F2` | `buddy` ⇔ `explain` 切替（音声でお知らせ） |
| **続きを再開** | `LCtrl+F3` | 予算超過で打ち切って保持していた続きを再開 |
| **終了** | `Ctrl+C`（コンソール上） | CeVIO AI を `CloseHost(0)` でクリーン終了 |

### ホットキーのカスタマイズ
[config.example.json](config.example.json)（または `config.json`）で任意の組み合わせに変更できます。左右の修飾キー（`LCtrl` / `RCtrl` / `LShift` / `RShift` / `LAlt` / `RAlt`）を区別して指定可能です。

- US キーボード等で「無変換」キーがない場合は、`LCtrl+F1` や `LCtrl+CapsLock`、`LShift+F1` などへの変更がおすすめです。
- トグル式（1回押して開始・もう1回押して停止）にしたい場合は `"record_mode": "toggle"` に変更してください。

## 設定リファレンス (`config.json`)

| キー | 既定値 | 説明 |
|---|---|---|
| `cast` | `"IA"` | CeVIO AI キャスト名（未一致時は利用可能な先頭キャストを自動選択） |
| `volume` / `speed` / `tone` / `tone_scale` / `alpha` | `50` | CeVIO AI 音声パラメータ（0〜100） |
| `budget_buddy` / `budget_explain` | `25.0` / `60.0` | モード別の発話秒数予算 |
| `model_buddy` / `model_explain` | `"gpt-4o-mini"` / `"gpt-4o"` | 各モードで使用するモデル ID |
| `llm_base_url` | `"https://api.openai.com/v1"` | OpenAI 互換 API のベース URL |
| `llm_api_key` | `""` | API キー（空なら `TAJVA_API_KEY` → `OPENAI_API_KEY` を参照） |
| `hotkey_record` | `"LCtrl+NonConvert"` | 録音ホットキー |
| `hotkey_mode` | `"LCtrl+F2"` | モード切替ホットキー |
| `hotkey_replay` | `"LCtrl+F3"` | 続き再開ホットキー |
| `record_mode` | `"ptt"` | `"ptt"`（Push-to-Talk）または `"toggle"` |
| `suppress_hotkey_key` | `true` | ホットキー発動時にトリガーキーが他アプリへ漏れるのを抑止 |
| `history_max_turns` | `10` | LLM に送信する直近の会話ターン数 |
| `history_persist_path` | `""` | 会話履歴を JSON 永続化する場合のパス（空ならメモリのみ） |
| `stt_model_path` | `"models/ggml-large-v3-turbo-q8_0.bin"` | Whisper GGML モデルファイルのパス |
| `stt_language` | `"ja"` | Whisper 認識言語 |
| `stt_use_gpu` | `true` | `true` で Vulkan GPU 優先（失敗時は CPU へ自動フォールバック）。`false` で CPU 固定 |
| `stt_gpu_device` | `0` | 複数 GPU 環境（ノートPC の内蔵GPU＋外部GPU 等）で使う GPU デバイス番号 |
| `mic_device_index` | `-1` | 録音デバイス番号（`-1` は既定、`--list-mics` で一覧確認） |
| `emotion_enabled` | `true` | 返答内容に応じた感情パラメータの簡易自動調整 |

## ソースからビルド・テストする

.NET 8 SDK が導入された Windows 環境で以下を実行します：

```powershell
# ビルド
dotnet build -c Release

# 段階別テストコマンド
.\bin\Release\net8.0-windows\win-x64\Tajva.exe --test-cevio        # Step 1: CeVIO COM Speak() 疎通
.\bin\Release\net8.0-windows\win-x64\Tajva.exe --test-stt          # Step 2: マイク → Whisper GPU 認識
.\bin\Release\net8.0-windows\win-x64\Tajva.exe --test-llm-mock     # Step 3: SSE ストリーム分割検証
.\bin\Release\net8.0-windows\win-x64\Tajva.exe --test-turn         # Step 4: 1ターン音声対話
.\bin\Release\net8.0-windows\win-x64\Tajva.exe --test-budget       # Step 5: GetTextDuration 予算制御
.\bin\Release\net8.0-windows\win-x64\Tajva.exe --test-interrupt    # Step 6: Stop() 割り込み検証
.\bin\Release\net8.0-windows\win-x64\Tajva.exe --test-mode-hotkey  # Step 7: モード切替・ホットキー検証

# 配布用 Self-Contained ZIP の作成（dist/Tajva-v0.1.0-win-x64.zip）
.\scripts\build-release.ps1
```

## トラブルシューティング

- **指定キャストが見つからない**: CeVIO AI の UI 言語設定によってキャスト名が英語表記（`Sato Sasara` など）か日本語表記（`さとうささら` など）かが異なります。`Tajva.exe --test-cevio` を実行すると利用可能キャスト一覧が表示されるため、そのまま `config.json` の `cast` に設定してください。
- **ホットキーが反応しない（管理者権限で動くゲーム上など）**: ゲーム側が管理者権限で起動している場合、Windows の UIPI 制限により通常権限プロセスのフックにキーが届かないことがあります。必要に応じて Tajva も管理者権限のターミナルから起動してください。
- **GPU で認識が不安定・重い／ノートPC で外部GPUを使いたい**: 起動ログに表示される `ggml_vulkan: 0 = ...` / `1 = ...` を確認し、`config.json` の `stt_gpu_device` に使いたい GPU 番号を指定してください。古い GPU 等で相性問題が出る場合は `"stt_use_gpu": false` で CPU モードへ切り替えられます。

## ライセンス・利用規約に関する注意

- 本プロジェクト（Tajva）のプログラム本体は **[MIT License](LICENSE)** の下で公開されています。
- **CeVIO AI および各トークボイスに関する重要事項**:
  - 本ツールを使用して音声を生成・再生・配信等を行う際は、**CeVIO AI 本体の利用規約**および**使用する各キャラクター／トークボイス（IA、さとうささら等）の権利元が定める音声利用ガイドライン・規約**を必ず遵守してください。
  - 本リポジトリには CeVIO AI 本体や音声ライブラリ、Whisper モデルファイルは一切含まれていません。
