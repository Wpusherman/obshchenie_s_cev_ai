# Changelog

All notable changes to this project will be documented in this file.

## [0.1.0] - 2026-11-27

### Added
- 完全ヘッドレス・1プロセス完結の Windows 向け音声対話クライアント（C# / .NET 8）
- CeVIO AI（チェビオ AI）COM 連携（`ServiceControl2V40` / `Talker2V40`）
  - `Speak()` 直接再生による wav ファイル非生成
  - `GetTextDuration()` による発話前秒数見積もり＆予算手前打ち切り・続き保持／再開
  - `Stop()` による即時割り込みと最新発話優先
  - 起動時 `StartHost(false)` / 終了時 `CloseHost(0)` の常駐管理
  - キャストの感情コンポーネント（日英両対応）への簡易感情反映
- ローカル GPU 音声認識（`NAudio` 16kHz メモリ録音 + `Whisper.net` Vulkan GPU 推論 + 起動時ウォームアップ）
- OpenAI 互換エンドポイント（`/chat/completions`）の SSE ストリーミング＆文単位分割・記号除去・直近 N ターン履歴管理
- Win32 低レベルキーボードフック（`WH_KEYBOARD_LL`）による Push-to-Talk（既定: `LCtrl+NonConvert`）および左右修飾キーの厳密な区別
- `buddy`（25秒・短文）／`explain`（60秒・解説）モード切替（音声通知付き）
- 初回起動時の `config.json` 自動生成＆Whisper モデル自動ダウンロード（`--download-model`）
- Self-Contained `win-x64` リリースパッケージビルドスクリプトおよび GitHub Actions CI / Release ワークフロー
