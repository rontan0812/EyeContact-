# EyeContact

セラピスト 1 人で迷わず使える、視線の計測・注意トレーニング・Sota のシステム。
旧システム([eyeTrackAnalysis](https://github.com/rontan0812/eyeTrackAnalysis))を、仕様書(2026-11-29)で「必要」とした機能だけに絞って作り直した物。
旧システムは研究用としてそのまま残す。消した機能(固視の検出・信頼区間・顔の自動検出・Glasses 3 など)が要るときは旧システムを使う。

## 使い方の流れ

起動 → **患者 ID を選ぶ** → ホームの大きな 4 つのボタン(**計測 / トレーニング / Sota / 結果**)。
どの画面も、上の帯に手順の案内(いまどこにいて次に何をするか)と、同じ場所に「🏠 ホーム」を出す。

| 入口 | 流れ |
|---|---|
| 計測 | 種類を選ぶ → 較正(既定 5 点) → 開始(黒い画面で 3・2・1 と音) → 決めた秒数で自動で止まる(音) → 保存(測り直しのおすすめ) |
| トレーニング | ゲームを選ぶ → 設定(前回の値) → 練習 → 開始(3・2・1 と音) → ゲーム → 患者に見せる結果画面(自動で保存) |
| Sota | つなぐ(SSH で自動起動) → カメラを見る(見ているかの判定) → 課題「右・左を向く」か操作(動き・話す) |
| 結果 | 患者の計測が新しい順に並ぶ → AOI を手で描く → 統計・滞在・タイムライン・図 → Excel / PNG に保存 → 前回との比較・患者に見せる |

## 機器

- **Eye Tracker 5**: 計測の視線と、トレーニングの視線での操作(トレーニングでは視線を保存しない。機器は「対話用」で開く)
- **Sota**: ロボットの操作・カメラ・課題
- **マウス**: 視線なしでの動作確認(トレーニングの入力方式で選べる)
- Glasses 3 は使わない

### Eye Tracker 5 の記録プログラム(eyeTrack.exe)

計測の視線の記録は、旧システムと同じく `eyeTrack.exe`(UDP で `c` / `s`)を使う。
`eyeTrack.exe` と `tobii_stream_engine.dll` は Tobii の配布物を含むので、**このリポジトリ(公開)には入れていない**。
旧システムの `eyeTrackBin\` にある 2 つを、このリポジトリ直下の `eyeTrackBin\` に写してからビルドすると、exe と同じフォルダに写される。
配布した exe(Actions の成果物)で使うときは、2 つを `EyeContact.exe` と同じフォルダに置く。

## データの保存

保存はすべて患者 ID のフォルダの下に自動で行う。患者を特定できる名前は入れず、ID だけを使う。データは Git に入れない。

```
<保存先>\<患者 ID>\                  (保存先は最初に 1 回だけ決める。既定は「ドキュメント\EyeContact」)
   成績_<患者 ID>.xlsx              計測の種類・ゲーム・Sota 課題・分析ごとにシート、1 回 1 行
   計測\<日時>_<種類>\              gaze_data.txt(視線。旧システムと同じ形)・*_raw.tsv / *_calibration.tsv(較正)・info.json
   Sota\<日時>\                     sota_camera.mp4 とコマごとの時刻・判定(_frames.csv)
```

- 「保存先の種類分け」を入れると、計測のフォルダの中を視線・記録の種類ごとに分ける(情報は `計測\info\<名前>.json`)
- Excel は列を 1 行目の見出しで照合して足す(旧システムの `TrainingResultBook` と同じ)。**見出しの文字は後から変えない**
- 「前回との比較」は、この Excel を読む

## 構成

| フォルダ | 中身 |
|---|---|
| `EyeContact/` | 画面(WPF、新しく作った物)。`Pages/` が各画面、`Devices/` が Eye Tracker 5・較正、`Sota/`、`Training/` がゲームの画面、`Core/` が保存先・成績の Excel |
| `GazeAnalysisCore/` | 旧システムから移したテスト済みの部品(較正の計算・測り直しのおすすめ・保存先・読み込み・AOI・Sota の判定) |
| `GazeTrainingCore/` | 旧システムから移したトレーニングのルールと選ぶ仕組み(累積注視) |
| `GazeAnalysisCore.Tests/` | 移した部品の単体テスト |
| `sotaBridge/` | Sota の中で動かすプログラム(SotaServer)。つなぐとき、無い・古いときは SSH で送る |
| `FaceModels/` | 顔の検出(YuNet、MIT ライセンス) |

## ビルド

Windows で `dotnet build EyeContact.slnx`、テストは `dotnet test GazeAnalysisCore.Tests`。
`feature/**` と `main` に push すると、GitHub Actions がビルド・テストをし、そのまま動かせる形(win-x64、.NET を入れなくても動く)を成果物に置く。

## 仮に決めたこと(仕様書の未決事項)

| 未決事項 | いまの実装 |
|---|---|
| 計測時間の既定値 | 黙って見つめる 30 秒・質問 120 秒・画像/動画 30 秒・Sota 30 秒(画面で変えると種類ごとに覚える) |
| 患者に見せる結果画面の数字(計測) | 黙って見つめる・質問 =「こちらを見ていた割合」、画像/動画 =「画面を見ていた割合」(どちらも視線が取れた割合)、Sota =「Sota を見ていた割合」。結果の画面からは、AOI があれば最初の AOI を見ていた割合 |
| かんたん・詳細表示 | 残した(詳細で分散・標準偏差・共分散・計測の長さ) |
| Sota の声 | Windows の声だけ(VOICEVOX は移していない) |
| 判定の個人調整 | 画面からは外した(`SotaCameraRecorder` の中の仕組みは残してあるので、戻すときは画面を足すだけ) |
| 画像入りの説明書 | まだ(画面が固まってから) |

## 使用している OSS・学習済みモデル

| 用途 | 名称 | ライセンス |
|---|---|---|
| 顔検出 | YuNet(`FaceModels/face_detection_yunet_2023mar.onnx`、OpenCV Zoo) | MIT(`FaceModels/LICENSE-YuNet.txt`) |
| Excel | ClosedXML | MIT |
| Sota の起動 | SSH.NET | MIT |
| カメラ・顔検出 | OpenCvSharp4 | Apache 2.0 |

## .exe にまとめる(そのまま動かせる形)

Visual Studio で「ビルド → EyeContact の発行」→「発行」を押すと、リポジトリ直下の `publish\EyeContact\` に
`EyeContact.exe` と必要なファイル一式ができる(.NET を入れていない Windows でも動く。設定は `EyeContact/Properties/PublishProfiles/FolderProfile.pubxml`)。
`eyeTrackBin\` に `eyeTrack.exe` と `tobii_stream_engine.dll` を置いてあれば、それも一緒に入る。
ほかの PC で使うときは `publish\EyeContact\` のフォルダごと写し、`EyeContact.exe` を開く。`publish\` は git に入れない。
