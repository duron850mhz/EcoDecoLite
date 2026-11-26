# EcoDeco Lite

動画/音声ファイルをドラッグ＆ドロップするだけで、ffmpegを使ってMP3へ一括変換するシンプルなWindowsツールです。
「えこでこツール」の代替として作成しました。

## 主な機能

- **ドラッグ＆ドロップ対応**：ファイル・フォルダ（サブフォルダ含む）をまとめて投入可能
- **対応拡張子の自動フィルタ**：動画/音声として扱える拡張子のみを変換対象にします
  (`.mp4 .mkv .mov .avi .wmv .flv .webm .m4v .ts .mpg .mpeg .3gp .mp3 .wav .aac .flac .ogg .m4a .wma .opus`)
- **並列変換**：CPUの論理コア数を上限に、複数ファイルを同時変換
- **ffmpeg存在チェック**：変換開始前に`ffmpeg -version`を実行して動作確認し、見つからない場合は設定を促す
- **音量正規化（loudnorm）**：設定でON/OFF可能
- **完了時の挙動**：
  - 全件成功 → 通知音を鳴らして自動終了（出力フォルダを開く設定も可）
  - 一部失敗 → エラー件数を通知し、詳細ログを既定の関連付けアプリ（通常メモ帳）で開く
- **設定の永続化**：ffmpegパス、出力先、ビットレート、並列数などを`config.json`に保存
- **ウィンドウ位置・サイズの記憶**：終了時の位置・サイズ・最大化状態を保存し、次回起動時に復元
  （画面構成が変わって画面外に出る場合は自動的に見える位置へ補正）

## 必要環境

- Windows
- [.NET 10 SDK](https://dotnet.microsoft.com/) （ビルド時）
- [ffmpeg](https://ffmpeg.org/download.html) （実行時。パスは初回起動後に「⚙ 設定」から指定）

## ビルド

```bash
dotnet build -c Release
```

## 配布用ビルド（単一exeに自己完結でまとめる）

```bash
dotnet publish -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true
```

出力先: `bin\Release\net10.0-windows\win-x64\publish\`

> ffmpeg.exeは同梱されません。別途入手し、初回起動後に「⚙ 設定」からパスを指定するか、
> exeと同じフォルダに配置してください。

## 使い方

1. アプリを起動する
2. 変換したい動画/音声ファイル、またはそれらを含むフォルダをウィンドウにドラッグ＆ドロップする
3. 自動的に変換が始まる
4. 成功時は通知音が鳴って終了、失敗があった場合はログが開く

設定（ffmpegパス、出力先フォルダ、完了音、並列数など）は「⚙ 設定」から変更できます。

## 実行時に生成されるファイル

| パス | 内容 |
|---|---|
| `config.json` | アプリの設定・ウィンドウ位置サイズ（実行ファイルと同じフォルダ） |
| `log/*.log`   | 変換エラーが発生した際のログ（30日経過分は自動削除） |

## ライセンス

（未定 - 必要に応じて追記してください）
