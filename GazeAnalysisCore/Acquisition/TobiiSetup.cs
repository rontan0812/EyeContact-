using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>
    /// Tobii Experience に同意しないまま Eye Tracker 5 を使えるようにする「EyeContactSetup」の計算部分
    /// (UI も Win32 も使わない)。2026-12-09 に実機で確かめた手順:
    ///
    /// 1. ドライバーとランタイムは入っている(ET5 をつなぐと Windows Update が入れる。Store アプリの同意は押さない)。
    /// 2. ProgramData\Tobii\Tobii Platform Runtime\&lt;機種&gt;\platform_runtime_database.db を、
    ///    同意して画面設定を済ませた PC のものに置き換える(暗号化されていて中身は読めない。
    ///    「保存済みの画面設定を読み込め」という記録がここに入っているらしく、これが無いとランタイムは
    ///    displayinfo.setpm / screenplane.setpm を読まずに既定の画面を使い、視線が出ない)。
    /// 3. 同じ場所の &lt;製造番号&gt;\displayinfo.setpm と screenplane.setpm を、その PC の画面に合わせて作る。
    /// 4. Tobii Service を起動し直す。ログ(pr_log0.txt)に「Restoring screen plane from disk」が出れば成功。
    /// キャリブレーションのデータは要らない(同意した PC でも「No local calibration found」のまま視線が出ている)。
    /// </summary>
    public static class TobiiSetup
    {
        /// <summary>
        /// Tobii Experience が書く screenplane.setpm の、画面の下の辺の位置(アイトラッカーから見た y・z、mm)と傾き。
        /// ノート PC 本体(15.3 型)でも外付け 27 型でも同じ値だった(取り付け位置は Tobii の既定値)。
        /// </summary>
        public const double DefaultBottomYmm = 10.267330169677734;
        /// <inheritdoc cref="DefaultBottomYmm"/>
        public const double DefaultBottomZmm = -3.100020170211792;
        /// <inheritdoc cref="DefaultBottomYmm"/>
        public const double DefaultTiltDeg = 20.0;

        /// <summary>displayinfo.setpm の全体の長さ(見出し 12 バイト + 本文 264 バイト)。</summary>
        public const int DisplayInfoLength = 276;

        /// <summary>
        /// 型を使わずに displayinfo.setpm を作る(見出しは 4, 1, 264、本文は「画面ID##eId:…#or:1#v:1.0」を 0 で埋める)。
        /// </summary>
        public static byte[] NewDisplayInfo(string instanceId, string eId)
        {
            if (string.IsNullOrWhiteSpace(instanceId)) throw new ArgumentException("画面ID が空です。", nameof(instanceId));
            if (eId == null || !Regex.IsMatch(eId, "^[0-9A-F]{20}$")) throw new ArgumentException("eId は EDID の 8〜17 バイト目(16 進 20 文字)です。", nameof(eId));
            string text = $"{instanceId}##eId:{eId}#or:1#v:1.0";
            if (text.Any(c => c < 0x20 || c > 0x7E)) throw new ArgumentException("画面ID に使えない文字があります。", nameof(instanceId));
            byte[] body = Encoding.ASCII.GetBytes(text);
            int bodyLength = DisplayInfoLength - 12;
            if (body.Length >= bodyLength) throw new ArgumentException("画面ID が長すぎて displayinfo.setpm に入りません。", nameof(instanceId));

            var file = new byte[DisplayInfoLength];
            BitConverter.GetBytes(4).CopyTo(file, 0);
            BitConverter.GetBytes(1).CopyTo(file, 4);
            BitConverter.GetBytes(bodyLength).CopyTo(file, 8);
            body.CopyTo(file, 12);
            return file;
        }

        /// <summary>
        /// 型を使わずに screenplane.setpm を作る。画面の 3 つの角(左下・左上・右上、mm)を、
        /// 下の辺は Tobii の既定の取り付け位置、アイトラッカーは画面の左右の真ん中として計算する。
        /// </summary>
        /// <param name="tiltDeg">画面の傾き(手前に倒した向きが正)。ノート PC は 20(Tobii の既定)、まっすぐ立てた外付けモニターは 0。</param>
        public static byte[] NewScreenPlane(double widthMm, double heightMm, double tiltDeg = DefaultTiltDeg)
        {
            if (!(widthMm > 0) || !(heightMm > 0) || widthMm > 3000 || heightMm > 3000)
                throw new ArgumentOutOfRangeException(nameof(widthMm), "画面の大きさが不正です。");
            if (double.IsNaN(tiltDeg) || tiltDeg < -45 || tiltDeg > 60)
                throw new ArgumentOutOfRangeException(nameof(tiltDeg), "画面の傾きが不正です(-45〜60 度)。");

            double t = tiltDeg * Math.PI / 180.0;
            double x = widthMm / 2;
            double y0 = DefaultBottomYmm, z0 = DefaultBottomZmm;
            double y1 = y0 + heightMm * Math.Cos(t), z1 = z0 + heightMm * Math.Sin(t);
            float[] v = { (float)-x, (float)y0, (float)z0, (float)-x, (float)y1, (float)z1, (float)x, (float)y1, (float)z1 };

            var file = new byte[48];
            BitConverter.GetBytes(4).CopyTo(file, 0);
            BitConverter.GetBytes(1).CopyTo(file, 4);
            BitConverter.GetBytes(36).CopyTo(file, 8);
            for (int i = 0; i < 9; i++) BitConverter.GetBytes(v[i]).CopyTo(file, 12 + i * 4);
            return file;
        }

        /// <summary>
        /// ランタイムの機種フォルダ(…\Tobii Platform Runtime\IS5LEYETRACKER5)の中のフォルダ名から、
        /// アイトラッカーの製造番号のフォルダ(IS5FF-100204608971 など)らしいものを選ぶ。
        /// ランタイムは ET5 をつなぐと、空のこのフォルダを自分で作る。
        /// </summary>
        public static bool LooksLikeSerialFolder(string name) =>
            !string.IsNullOrEmpty(name) && Regex.IsMatch(name, "^[A-Za-z0-9]+-[A-Za-z0-9]+$");

        /// <summary>ランタイムのログ(pr_log0.txt)から読み取った、画面設定の読み込みの結果。</summary>
        public enum ScreenPlaneLoad
        {
            /// <summary>まだ起動の記録が無い(アイトラッカーがつながっていない、または待ち時間が足りない)。</summary>
            NotYet,
            /// <summary>保存した画面設定を読み込んだ(成功)。</summary>
            Restored,
            /// <summary>既定の画面を使った(保存した画面設定が読まれていない。視線は出ない)。</summary>
            Default,
        }

        /// <summary>
        /// ランタイムのログの行のうち、<paramref name="since"/> 以降の起動で画面設定を読み込んだかを見る。
        /// 対象の行は「2026-12-09 13:13:46.659 [I] …」の形(先頭が日時)。後の行ほど新しい。
        /// </summary>
        public static ScreenPlaneLoad CheckLog(IEnumerable<string> lines, DateTime since)
        {
            var result = ScreenPlaneLoad.NotYet;
            foreach (string line in lines)
            {
                if (line.Length < 23) continue;
                if (!DateTime.TryParseExact(line.Substring(0, 23), "yyyy-MM-dd HH:mm:ss.fff",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime at)) continue;
                if (at < since) continue;
                if (line.Contains("Restoring screen plane from disk", StringComparison.Ordinal)) result = ScreenPlaneLoad.Restored;
                else if (line.Contains("Setting default screen plane", StringComparison.Ordinal)) result = ScreenPlaneLoad.Default;
            }
            return result;
        }

        /// <summary>ログのファイルを、書き込み中でも読む(読めなければ空)。</summary>
        public static IReadOnlyList<string> ReadSharedLines(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                var list = new List<string>();
                string? l;
                while ((l = sr.ReadLine()) != null) list.Add(l);
                return list;
            }
            catch (IOException) { return Array.Empty<string>(); }
            catch (UnauthorizedAccessException) { return Array.Empty<string>(); }
        }
    }
}
