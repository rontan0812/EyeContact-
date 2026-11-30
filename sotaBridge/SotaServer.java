package sotabridge;

import jp.vstone.RobotLib.*;
import jp.vstone.camera.CameraCapture;
import jp.vstone.sotatalk.TextToSpeechSota;

import java.awt.Color;
import java.awt.image.BufferedImage;
import javax.imageio.ImageIO;
import java.io.*;
import java.net.*;

/**
 * Sota側で常駐させるコマンドサーバ。
 * PC(WPF)から1行1コマンドで受け取り、完了したら "OK" を返す。
 *
 * コマンド一覧:
 *   HOME                  基本姿勢
 *   ATTEND                呼びかけ（目LED点滅→正面で静止＝相互注視の準備）
 *   LOOK_USER             相手の顔の方を向いて静止
 *   POINT L|C|R           画面の左/中央/右を首＋腕で指し示す（視線誘導）
 *   NOD                   うなずき
 *   PRAISE                正解フィードバック（うなずき＋腕を少し上げる＋緑LED）
 *   ENCOURAGE             不正解・待機時（小さく首かしげ。否定的な動きはしない）
 *   WAVE                  相手の方を向いて右手を振る（呼びかけを強めるとき）
 *   RAISE_R / RAISE_L     右手 / 左手を上げて止める（HOME で戻す）
 *   LED r g b             目の色を変える（0-255）
 *   SAY テキスト           話す（終わるまで返さない）
 *   SAYWITH ジェスチャ名 テキスト   話しながらジェスチャ（例: SAYWITH POINT_L 左を見てください）
 *   PLAYWAV バイト数 記録用の文      この行のすぐ後に wav のバイト列が続く。受け取って鳴らし、鳴り終わったら返す
 *                                   （PC の VOICEVOX で作った音声。本体の SotaClient.SendWavAsync）
 *
 * ※サーボ ID(1〜8)と基本姿勢 {0,-900,0,900,0,0,0,0} は実機の sotalib.jar(CSotaMotion)で確認済み。
 *   それ以外の角度(首を上げる・指す・手を振る など)は仮の値。実機で 1 つずつ確認して定数を直すこと。
 * ※Sota内のJavaは古いので、ビルド時のtargetを1.8に合わせる。
 */
public class SotaServer {

    static final int PORT = 50000;
    static final int CAMERA_PORT = 8080;   // 頭のカメラの映像(http://<SotaのIP>:8080/ で見られる)

    // サーボID: 1胴体ヨー 2左肩 3左肘 4右肩 5右肘 6首ヨー 7首ピッチ 8首ロール（単位0.1度）
    static final Byte[] IDS = {1, 2, 3, 4, 5, 6, 7, 8};
    static final short[] HOME = {0, -900, 0, 900, 0, 0, 0, 0};

    // ---- 実機調整用の定数 ----
    static final short HEAD_UP    = -100;  // 相手の顔を見る首ピッチ（座った人の顔が上にある想定）。符号要確認
    static final short HEAD_YAW_L =  300;  // 画面左を向く首ヨー。符号要確認
    static final short HEAD_YAW_R = -300;
    static final short BODY_YAW_L =  150;
    static final short BODY_YAW_R = -150;
    static final short ARM_FWD_R  =  100;  // 右腕をほぼ前に出す肩角度
    static final short ARM_FWD_L  = -100;
    static final short NOD_DEPTH  =  150;  // うなずきの深さ
    static final short ARM_UP_R   = -300;  // 手を振るときの右肩(腕を上げた状態)。符号要確認
    static final short ELBOW_WAVE =  300;  // 手を振るときの右肘の振れ幅
    static final int   SLOW_MS    =  700;  // 注意障害の人向けに動きはゆっくりめ

    static CRobotMem mem;
    static CSotaMotion motion;

    public static void main(String[] args) throws Exception {
        mem = new CRobotMem();
        motion = new CSotaMotion(mem);
        if (!mem.Connect()) {
            System.err.println("Sota接続失敗");
            return;
        }
        motion.InitRobot_Sota();
        motion.ServoOn();
        Runtime.getRuntime().addShutdownHook(new Thread(() -> motion.ServoOff()));
        home(1000);
        led(Color.WHITE);

        startCameraServer();

        ServerSocket ss = new ServerSocket(PORT);
        System.out.println("listening " + PORT);
        while (true) {
            // 行(コマンド)とバイト列(wav)が混ざるので、BufferedReader は使わず 1 本の InputStream から自前で読む
            // (BufferedReader は先読みするため、行の後ろに続く wav の先頭を食ってしまう)。
            try (Socket s = ss.accept();
                 InputStream in = new BufferedInputStream(s.getInputStream());
                 PrintWriter out = new PrintWriter(new OutputStreamWriter(s.getOutputStream(), "UTF-8"), true)) {
                System.out.println("client: " + s.getRemoteSocketAddress());
                String line;
                while ((line = readLine(in)) != null) {
                    line = line.trim();
                    if (line.isEmpty()) continue;
                    if (line.startsWith("PLAYWAV ")) {
                        // バイト数が読めないと、続くバイト列の終わりが分からず以後の行がずれる。その場合は切断する。
                        String[] p = line.split(" ", 3);
                        int n = Integer.parseInt(p[1]);
                        if (n <= 0 || n > MAX_WAV_BYTES) throw new IOException("PLAYWAV のバイト数が範囲外: " + n);
                        byte[] wav = readFully(in, n);
                        try {
                            playWav(wav);
                            out.println("OK");
                        } catch (Exception e) {
                            out.println("ERR " + e.getMessage());
                        }
                        continue;
                    }
                    try {
                        handle(line);
                        out.println("OK");
                    } catch (Exception e) {
                        out.println("ERR " + e.getMessage());
                    }
                }
            } catch (IOException | NumberFormatException e) {
                System.err.println("connection closed: " + e.getMessage());
            }
            home(800); // 切断されたら基本姿勢に戻す
        }
    }

    static void handle(String line) throws Exception {
        String[] p = line.split(" ", 3);
        String cmd = p[0].toUpperCase();
        switch (cmd) {
            case "HOME":      home(SLOW_MS); break;
            case "ATTEND":    attend(); break;
            case "LOOK_USER": lookUser(); break;
            case "POINT":     point(p.length > 1 ? p[1].toUpperCase() : "C"); break;
            case "NOD":       nod(); break;
            case "PRAISE":    praise(); break;
            case "ENCOURAGE": encourage(); break;
            case "WAVE":      wave(); break;
            case "RAISE_R":   raise(true); break;
            case "RAISE_L":   raise(false); break;
            case "LED": {
                String[] c = line.split(" ");
                led(new Color(Integer.parseInt(c[1]), Integer.parseInt(c[2]), Integer.parseInt(c[3])));
                break;
            }
            case "SAY":
                say(line.substring(4));
                break;
            case "SAYWITH": {
                if (p.length < 3) throw new IllegalArgumentException("SAYWITH <GESTURE> <text>");
                final String g = p[1].toUpperCase();
                Thread t = new Thread(() -> {
                    try { gesture(g); } catch (Exception ignored) { }
                });
                t.start();          // ジェスチャを先に始める（発話より少し先行させると理解しやすい）
                say(p[2]);
                t.join();
                break;
            }
            default:
                throw new IllegalArgumentException("unknown command: " + cmd);
        }
    }

    static void gesture(String g) {
        switch (g) {
            case "NOD":       nod(); break;
            case "PRAISE":    praise(); break;
            case "ENCOURAGE": encourage(); break;
            case "WAVE":      wave(); break;
            case "ATTEND":    attend(); break;
            case "LOOK_USER": lookUser(); break;
            case "POINT_L":   point("L"); break;
            case "POINT_C":   point("C"); break;
            case "POINT_R":   point("R"); break;
            default: break;
        }
    }

    // ---------------- ジェスチャ ----------------

    /** 呼びかけ：目を2回点滅 → 相手の方を向いて静止（ここで相手がSotaを見るかを測る） */
    static void attend() {
        for (int i = 0; i < 2; i++) {
            led(Color.BLACK);
            CRobotUtil.wait(150);
            led(Color.CYAN);
            CRobotUtil.wait(150);
        }
        lookUser();
    }

    static void lookUser() {
        short[] v = HOME.clone();
        v[6] = HEAD_UP;
        move(v, SLOW_MS);
    }

    /** 首と胴体を先に向け、腕で指す。視線の手がかり（首）→指差しの順 */
    static void point(String side) {
        short[] v = HOME.clone();
        if (side.equals("L")) {
            v[0] = BODY_YAW_L; v[5] = HEAD_YAW_L;
            move(v, SLOW_MS);
            v[1] = ARM_FWD_L;
        } else if (side.equals("R")) {
            v[0] = BODY_YAW_R; v[5] = HEAD_YAW_R;
            move(v, SLOW_MS);
            v[3] = ARM_FWD_R;
        } else {
            v[3] = ARM_FWD_R;
        }
        move(v, SLOW_MS);
        CRobotUtil.wait(800); // 指したまま少し保持（すぐ戻すと追えない）
    }

    static void nod() {
        short[] v = HOME.clone();
        v[6] = HEAD_UP;
        short[] down = v.clone();
        down[6] = (short) (HEAD_UP + NOD_DEPTH);
        move(down, 300);
        move(v, 300);
    }

    static void praise() {
        led(Color.GREEN);
        short[] v = HOME.clone();
        v[6] = HEAD_UP;
        v[1] = -400; v[3] = 400; // 両腕を少し上げる
        move(v, 500);
        nod();
        move(HOME, SLOW_MS);
        led(Color.WHITE);
    }

    static void encourage() {
        led(new Color(255, 180, 0));
        short[] v = HOME.clone();
        v[6] = HEAD_UP;
        v[7] = 150; // 首かしげ（ロール）
        move(v, 500);
        CRobotUtil.wait(400);
        v[7] = 0;
        move(v, 500);
        led(Color.WHITE);
    }

    /**
     * 片手を上げて止める。肩の角度は sotalib の初期姿勢(左肩 -900・右肩 900 = 腕を下ろした状態)から、
     * 0 が前に水平、それを越えると上、という向きの想定。まずは控えめに(水平より少し上)。
     */
    static void raise(boolean right) {
        short[] v = HOME.clone();
        v[6] = HEAD_UP;
        if (right) v[3] = ARM_UP_R; else v[1] = (short) -ARM_UP_R;
        move(v, SLOW_MS);
    }

    /** 手を振る：相手の方を向き、右腕を上げて肘を 2 往復させる */
    static void wave() {
        led(Color.CYAN);
        short[] v = HOME.clone();
        v[6] = HEAD_UP;
        v[3] = ARM_UP_R;
        move(v, 500);
        for (int i = 0; i < 2; i++) {
            v[4] = ELBOW_WAVE;
            move(v, 250);
            v[4] = (short) -ELBOW_WAVE;
            move(v, 250);
        }
        v[4] = 0;
        move(v, 250);
        move(HOME, SLOW_MS);
        led(Color.WHITE);
    }

    // ---------------- 低レベル ----------------

    static void home(int ms) { move(HOME, ms); }

    static void move(short[] vals, int ms) {
        CRobotPose pose = new CRobotPose();
        Short[] s = new Short[vals.length];
        for (int i = 0; i < vals.length; i++) s[i] = vals[i];
        pose.SetPose(IDS, s);
        motion.play(pose, ms);
        motion.waitEndinterpAll();   // 動き終わるまで待つ(sotalib の CRobotMotion)
    }

    static void led(Color eye) {
        CRobotPose pose = new CRobotPose();
        pose.setLED_Sota(eye, eye, 255, Color.GREEN);
        motion.play(pose, 100);
        CRobotUtil.wait(100);
    }

    static final int MAX_WAV_BYTES = 10 * 1024 * 1024; // 本体の SotaClient.MaxWavBytes とそろえる

    /** 受け取った wav を一時ファイルにして鳴らす。鳴り終わるまで戻らない。 */
    static void playWav(byte[] wav) throws IOException {
        File f = File.createTempFile("sota_voice_", ".wav");
        try {
            try (FileOutputStream fo = new FileOutputStream(f)) { fo.write(wav); }
            CPlayWave.PlayWave(f.getAbsolutePath(), true);
        } finally {
            f.delete();
        }
    }

    /** \n までを 1 行として UTF-8 で読む(\r は捨てる)。接続が閉じたら null。 */
    static String readLine(InputStream in) throws IOException {
        ByteArrayOutputStream buf = new ByteArrayOutputStream();
        int c;
        while ((c = in.read()) != -1) {
            if (c == '\n') return new String(buf.toByteArray(), "UTF-8");
            if (c != '\r') buf.write(c);
        }
        return buf.size() > 0 ? new String(buf.toByteArray(), "UTF-8") : null;
    }

    static byte[] readFully(InputStream in, int n) throws IOException {
        byte[] b = new byte[n];
        int off = 0;
        while (off < n) {
            int r = in.read(b, off, n - off);
            if (r < 0) throw new EOFException("wav の途中で接続が切れました");
            off += r;
        }
        return b;
    }

    // ---------------- 頭のカメラ ----------------
    //  http://<SotaのIP>:8080/          … 動画(MJPEG)。ブラウザでそのまま見られる。本体の「見ているかの判定」のカメラ欄にも入れられる
    //  http://<SotaのIP>:8080/snap.jpg  … 静止画 1 枚
    //  カメラは最初に見られたときに開く(sotalib の CameraCapture、/dev/video0、640x480)。

    static final Object camLock = new Object();
    static CameraCapture cam;
    static byte[] latestJpeg;
    static long latestSeq;
    static volatile long lastClientMs;
    static Thread grabber;

    static void startCameraServer() {
        Thread t = new Thread(() -> {
            try (ServerSocket cs = new ServerSocket(CAMERA_PORT)) {
                System.out.println("camera http " + CAMERA_PORT);
                while (true) {
                    final Socket c = cs.accept();
                    Thread h = new Thread(() -> serveCamera(c));
                    h.setDaemon(true);
                    h.start();
                }
            } catch (IOException e) {
                System.err.println("camera server stopped: " + e.getMessage());
            }
        });
        t.setDaemon(true);
        t.start();
    }

    static void serveCamera(Socket c) {
        try (Socket s = c;
             InputStream in = new BufferedInputStream(s.getInputStream());
             OutputStream out = new BufferedOutputStream(s.getOutputStream())) {
            String req = readLine(in);
            if (req == null) return;
            String line;
            while ((line = readLine(in)) != null && !line.isEmpty()) { /* ヘッダは読み捨て */ }
            String path = req.split(" ").length > 1 ? req.split(" ")[1] : "/";

            String err = ensureCamera();
            if (err != null) {
                byte[] body = ("camera error: " + err + "\n").getBytes("UTF-8");
                out.write(("HTTP/1.0 503 Service Unavailable\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: "
                        + body.length + "\r\n\r\n").getBytes("US-ASCII"));
                out.write(body);
                out.flush();
                return;
            }

            if (path.startsWith("/snap")) {
                byte[] jpg = waitFrame(-1);
                out.write(("HTTP/1.0 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: " + jpg.length
                        + "\r\nCache-Control: no-cache\r\n\r\n").getBytes("US-ASCII"));
                out.write(jpg);
                out.flush();
                return;
            }

            out.write(("HTTP/1.0 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\n"
                    + "Cache-Control: no-cache\r\n\r\n").getBytes("US-ASCII"));
            long seq = -1;
            while (true) {
                byte[] jpg;
                synchronized (camLock) {
                    // カメラを開いた直後はまだ 1 枚も無い(latestJpeg が null)。届くまで待つ
                    // (待たずに書こうとすると例外で接続が切れ、最初の「映像を表示」が失敗していた)
                    while (latestJpeg == null || latestSeq == seq) camLock.wait(2000);
                    jpg = latestJpeg;
                    seq = latestSeq;
                }
                lastClientMs = System.currentTimeMillis();
                out.write(("--frame\r\nContent-Type: image/jpeg\r\nContent-Length: " + jpg.length + "\r\n\r\n")
                        .getBytes("US-ASCII"));
                out.write(jpg);
                out.write("\r\n".getBytes("US-ASCII"));
                out.flush();
            }
        } catch (Exception ignored) {
            // 見ている側が切った
        }
    }

    /** カメラを開き、取り込みのスレッドを動かす。だめなら理由。 */
    static String ensureCamera() {
        synchronized (camLock) {
            lastClientMs = System.currentTimeMillis();
            if (grabber != null && grabber.isAlive()) return null;
            try {
                if (cam == null) {
                    cam = new CameraCapture(CameraCapture.CAP_IMAGE_SIZE_VGA, CameraCapture.CAP_FORMAT_MJPG);
                    cam.openDevice("/dev/video0");
                }
            } catch (Throwable e) {
                cam = null;
                return "カメラを開けませんでした(" + e + ")。Sota の標準アプリがカメラを使っていないか確かめてください";
            }
            grabber = new Thread(SotaServer::grabLoop);
            grabber.setDaemon(true);
            grabber.start();
            return null;
        }
    }

    /** 見ている人がいる間だけ撮り続ける(10 秒だれも見なければ止める)。 */
    static void grabLoop() {
        while (System.currentTimeMillis() - lastClientMs < 10000) {
            try {
                cam.snap();
                byte[] jpg = toJpeg(cam);
                synchronized (camLock) {
                    latestJpeg = jpg;
                    latestSeq++;
                    camLock.notifyAll();
                }
            } catch (Throwable e) {
                System.err.println("camera snap failed: " + e);
                CRobotUtil.wait(200);
            }
        }
    }

    /**
     * 取り込んだ 1 枚を JPEG にする。MJPG で取り込んだ生データがそのまま JPEG ならそれを使う。
     * ハフマン表(DHT)の無い MJPEG は表示できないソフトがあるので、その場合は画像に戻して JPEG に書き直す。
     */
    static byte[] toJpeg(CameraCapture c) throws IOException {
        byte[] raw = c.getImageRawData();
        if (raw != null && raw.length > 4 && (raw[0] & 0xFF) == 0xFF && (raw[1] & 0xFF) == 0xD8 && hasDht(raw)) return raw;
        BufferedImage img = c.RawtoBufferedImage();
        ByteArrayOutputStream bo = new ByteArrayOutputStream();
        ImageIO.write(img, "jpg", bo);
        return bo.toByteArray();
    }

    static boolean hasDht(byte[] b) {
        int n = Math.min(b.length - 1, 2000);   // DHT はふつう先頭近くにある
        for (int i = 2; i < n; i++) if ((b[i] & 0xFF) == 0xFF && (b[i + 1] & 0xFF) == 0xC4) return true;
        return false;
    }

    static byte[] waitFrame(long afterSeq) throws InterruptedException {
        synchronized (camLock) {
            long until = System.currentTimeMillis() + 5000;
            while ((latestJpeg == null || latestSeq == afterSeq) && System.currentTimeMillis() < until) camLock.wait(500);
            if (latestJpeg == null) throw new InterruptedException("no frame");
            return latestJpeg;
        }
    }

    static void say(String text) {
        String wav = TextToSpeechSota.getTTSFile(text);
        if (wav != null) CPlayWave.PlayWave(wav, true);
    }
}
