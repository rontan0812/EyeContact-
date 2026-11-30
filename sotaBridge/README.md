# sotaBridge

本体（WPF）の「🤖 Sota」ウィンドウから、ロボット Sota（ヴイストン）を動かすための Sota 側プログラム。
Sota の中で `SotaServer` を常駐させ、本体の `SotaClient`（`Sota/SotaClient.cs`）が TCP でコマンドを送る。

> 研究室の Sota（Edison 版、Java 1.8.0_40）の `/home/vstone/lib/sotalib.jar` に対してビルドが通ることは確認済み。
> サーボ ID(1〜8)と基本姿勢 `{0,-900,0,900,0,0,0,0}` も sotalib の `CSotaMotion` と一致。
> それ以外の角度（首を上げる・指す・手を上げる・手を振る）は仮の値なので、実機で確かめて定数を直す。

## 通信の決まり

- ポート: `50000`（`SotaServer.PORT` と本体の画面の「ポート」をそろえる）
- 文字コード: UTF-8（BOM なし）、1 行 = 1 コマンド、改行は `\n`
- Sota は動き・発話を**終えてから** `OK` か `ERR <理由>` を 1 行返す。本体は返事が来るまで次を送らない
- 接続が切れたら、Sota は基本姿勢に戻る

| コマンド | 動き |
|---|---|
| `HOME` | 基本姿勢 |
| `ATTEND` | 呼びかけ（目のLEDを2回点滅 → 相手の方を向いて止まる） |
| `LOOK_USER` | 相手の方を向いて止まる |
| `POINT L` / `POINT C` / `POINT R` | 首と体を向けてから腕で指す（**Sota から見た**左・正面・右） |
| `NOD` | うなずく |
| `PRAISE` | ほめる（緑に光る＋腕を上げる＋うなずく） |
| `ENCOURAGE` | はげます（橙に光る＋首をかしげる） |
| `WAVE` | 手を振る（相手の方を向き、右手を振る） |
| `RAISE_R` / `RAISE_L` | 右手 / 左手を上げて止める（`HOME` で戻す） |
| `LED r g b` | 目の色（0〜255） |
| `SAY <文>` | 話す（Sota 本体の音声合成。ライセンスが要るため、本体のアプリからは使っていない） |
| `SAYWITH <動き> <文>` | 話しながら動く（動き: `NOD` `PRAISE` `ENCOURAGE` `WAVE` `ATTEND` `LOOK_USER` `POINT_L` `POINT_C` `POINT_R`） |
| `PLAYWAV <バイト数> <記録用の文>` | この行の直後に wav のバイト列（バイト数ぶん）が続く。受け取って Sota のスピーカーで鳴らし、鳴り終わったら返事する。本体が Windows の声で作った音声を送るのに使う（上限 10MB） |

動きを足すときは、`SotaServer.java` の `handle()`（と `SAYWITH` 用の `gesture()`）と、本体の `MainWindow.xaml` のボタンの `Tag` を両方足す。

## 頭のカメラの映像

`SotaServer` を起動すると、頭のカメラの映像も配信する（sotalib の `CameraCapture`、`/dev/video0`、640×480。
カメラは最初に見られたときに開き、10 秒だれも見なければ撮るのをやめる）。

- 動画: `http://<SotaのIP>:8080/` … ブラウザでそのまま見られる。本体の Sota ウィンドウの「カメラ映像」はこれを受け取る
- 静止画: `http://<SotaのIP>:8080/snap.jpg` … 1 枚。ブラウザで開いて保存できる

`camera error` と出るときは、Sota の標準アプリがカメラを使っている可能性がある。

## 実機で最初に確かめること

1. **サーボの向きと角度**: `SotaServer.java` 冒頭の定数（`HEAD_UP`、`HEAD_YAW_L/R`、`ARM_FWD_L/R` など）は仮の値。
   1 つずつ動かして、符号と大きさを直す。サーボ ID は 1 胴体ヨー / 2 左肩 / 3 左肘 / 4 右肩 / 5 右肘 / 6 首ヨー / 7 首ピッチ / 8 首ロール（単位 0.1 度）の想定。
2. **音声**: 本体は Windows に入っている声で PC が wav を作り、`PLAYWAV` で送る。Sota で鳴るか、音が途切れないかを確かめる。
   Sota 本体の音声合成（`SAY`、Sota クラウド）はライセンスが要るため、本体のアプリからは使っていない。
3. **Java の版**: Sota の中の Java は古い。ビルドは `--release 8`（または `-source 1.8 -target 1.8`）にする。

## 起動（ふだんは何もしなくてよい）

本体の Sota ウィンドウで「🔌 接続」を押すと、SotaServer が動いていなければ本体が SSH（root / 既定 `edison00`）で Sota につなぎ、
本体に入っている `SotaServer.jar`（このフォルダの jar をビルド出力にコピーしたもの）を `/home/vstone/` に送って（md5 が違うときだけ）、
裏で起動する（出力は Sota の `/tmp/sotaserver.log`）。中身は本体の `Sota/SotaLauncher.cs`。
なので **`SotaServer.java` を直したら、jar をビルドし直してこのフォルダに置き、コミットする**（次の接続で Sota の jar が入れ替わる）。

## ビルドと手動での起動（Eclipse 不要）

Sota の `/home/vstone/lib/*.jar` を PC の `sotaBridge/lib/` にコピーし（このフォルダは Git に入れない）、それに対してビルドする。

```sh
# Sota のライブラリを PC へ(Windows のコマンドプロンプト。パスワード edison00)
scp root@<SotaのIP>:/home/vstone/lib/*.jar sotaBridge\lib\

# ビルド(JDK がある環境で。Sota の Java は 1.8 なので --release 8)
javac --release 8 -encoding UTF-8 -cp "sotaBridge/lib/*" -d out sotaBridge/SotaServer.java
jar cfm sotaBridge/SotaServer.jar manifest.txt -C out .
# manifest.txt: Main-Class: sotabridge.SotaServer / Class-Path: lib/sotalib.jar lib/SRClientHelper.jar … (lib 内の jar をすべて)
```

Sota へ送って起動する（`/home/vstone/` に置くと、jar の Class-Path がそのまま `/home/vstone/lib/` を指す）:

```sh
scp sotaBridge\SotaServer.jar root@<SotaのIP>:/home/vstone/
ssh root@<SotaのIP>
cd /home/vstone && /home/vstone/java/jdk1.8.0_40/bin/java -Djava.library.path=/home/vstone/lib -jar SotaServer.jar
```

起動すると `listening 50000` と出る。そのあと本体の「🤖 Sota」ウィンドウで IP アドレスを入れて「接続」を押す。
止めるときは Ctrl+C（Sota は基本姿勢に戻らないことがあるので、止める前に「🏠 基本姿勢」を押しておく）。
