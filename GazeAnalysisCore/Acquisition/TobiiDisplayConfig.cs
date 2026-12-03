using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>
    /// Eye Tracker 5 がどのモニタを追跡するか(Tobii の画面設定)を、Tobii Experience を開かずに書き換えるための部品。
    /// UI も Win32 も使わない計算だけをここに置く(ファイルの組み立てと読み取り)。
    ///
    /// Tobii の画面設定は次の 3 つに分かれて保存されている(2026-12 に実機で確認。形式は非公開なので、
    /// 想定と違う形のファイルが来たら書き換えずに止める)。
    /// - ランタイム側(大元): ProgramData\Tobii\Tobii Platform Runtime\&lt;機種&gt;\&lt;製造番号&gt;\
    ///   - displayinfo.setpm: 見出し 12 バイト(4, 1, 本文の長さ)+ 「画面ID##eId:EDID の一部#or:1#v:1.0」を 0 で埋めた本文
    ///   - screenplane.setpm: 見出し 12 バイト(4, 1, 36)+ 画面の 3 つの角(左下・左上・右上)の座標(mm、float×9)
    /// - 利用者側(控え): %APPDATA%\Tobii\Tobii Interaction\engine.trackingSpaces.txt(JSON)
    ///   Tobii は起動時にランタイム側の値で控えを上書きするので、両方をそろえて書く。
    /// </summary>
    public static class TobiiDisplayConfig
    {
        private const int Magic = 4;
        private const int FormatVersion = 1;
        private const int ScreenPlaneBodyLength = 36;

        /// <summary>EDID から取った値。</summary>
        /// <param name="EId">Tobii が displayinfo.setpm に書く識別子(EDID の 8〜17 バイト目を 16 進の大文字で)。</param>
        /// <param name="WidthMm">見える部分の幅(mm)。取れなければ null。</param>
        /// <param name="HeightMm">同・高さ。</param>
        public sealed record EdidInfo(string EId, double? WidthMm, double? HeightMm);

        /// <summary>
        /// EnumDisplayDevices(EDD_GET_DEVICE_INTERFACE_NAME)が返す
        /// 「\\?\DISPLAY#LEN9192#4&amp;15a3ee7d&amp;0&amp;UID8388688#{...}」を、
        /// Tobii が使う「DISPLAY\LEN9192\4&amp;15A3EE7D&amp;0&amp;UID8388688」に直す。形が違えば null。
        /// </summary>
        public static string? InstanceIdFromInterfacePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string p = path.Trim();
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p.Substring(4);
            var parts = p.Split('#');
            if (parts.Length < 3) return null;
            if (!parts[0].Equals("DISPLAY", StringComparison.OrdinalIgnoreCase)) return null;
            if (parts[1].Length == 0 || parts[2].Length == 0) return null;
            return $"DISPLAY\\{parts[1]}\\{parts[2]}".ToUpperInvariant();
        }

        /// <summary>画面ID から、レジストリの Enum\ 以下の場所(DISPLAY\型番\インスタンス)を返す。</summary>
        public static string RegistryEnumPath(string instanceId) => @"SYSTEM\CurrentControlSet\Enum\" + instanceId;

        /// <summary>EDID(128 バイト以上)を読む。EDID の形でなければ null。</summary>
        public static EdidInfo? ParseEdid(byte[]? edid)
        {
            if (edid == null || edid.Length < 128) return null;
            byte[] header = { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 };
            for (int i = 0; i < header.Length; i++)
                if (edid[i] != header[i]) return null;

            string eid = string.Concat(edid.Skip(8).Take(10).Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

            double? w = null, h = null;
            // 最初の詳細タイミング(54 バイト目から)に mm 単位の大きさがある。ピクセルクロックが 0 なら別の記述子。
            if (edid[54] != 0 || edid[55] != 0)
            {
                int wmm = edid[66] | ((edid[68] >> 4) << 8);
                int hmm = edid[67] | ((edid[68] & 0x0F) << 8);
                if (wmm > 0 && hmm > 0) { w = wmm; h = hmm; }
            }
            // 無ければ基本情報の cm 単位の値。
            if (w == null && edid[21] > 0 && edid[22] > 0) { w = edid[21] * 10.0; h = edid[22] * 10.0; }
            return new EdidInfo(eid, w, h);
        }

        /// <summary>displayinfo.setpm に書かれている画面ID(「##」の前)。形が違えば null。</summary>
        public static string? ReadDisplayInfoId(byte[]? file)
        {
            string? text = ReadDisplayInfoText(file);
            if (text == null) return null;
            int sep = text.IndexOf("##", StringComparison.Ordinal);
            return sep > 0 ? text.Substring(0, sep) : null;
        }

        private static string? ReadDisplayInfoText(byte[]? file)
        {
            if (file == null || file.Length < 12) return null;
            int magic = BitConverter.ToInt32(file, 0), ver = BitConverter.ToInt32(file, 4), len = BitConverter.ToInt32(file, 8);
            if (magic != Magic || ver != FormatVersion || len != file.Length - 12) return null;
            int end = Array.IndexOf(file, (byte)0, 12);
            if (end < 0) end = file.Length;
            return Encoding.ASCII.GetString(file, 12, end - 12);
        }

        /// <summary>
        /// 今の displayinfo.setpm を型にして、別の画面の displayinfo.setpm を作る(見出しと長さは型のまま)。
        /// 型が想定と違う形なら例外(書き換えない)。
        /// </summary>
        public static byte[] BuildDisplayInfo(byte[] template, string instanceId, string eId)
        {
            string? old = ReadDisplayInfoText(template)
                ?? throw new FormatException("Tobii の displayinfo.setpm が想定と違う形です(Tobii の更新で変わった可能性)。");
            // 「#or:1#v:1.0」などの後ろの部分は、今のファイルのものをそのまま使う。
            int tail = old.IndexOf("#or:", StringComparison.Ordinal);
            string rest = tail >= 0 ? old.Substring(tail) : "#or:1#v:1.0";
            string text = $"{instanceId}##eId:{eId}{rest}";
            byte[] body = Encoding.ASCII.GetBytes(text);
            int len = template.Length - 12;
            if (body.Length >= len) throw new FormatException("画面ID が長すぎて displayinfo.setpm に入りません。");
            var result = new byte[template.Length];
            Array.Copy(template, result, 12);
            Array.Copy(body, 0, result, 12, body.Length);
            return result;
        }

        /// <summary>screenplane.setpm の 3 つの角(左下・左上・右上、mm)。形が違えば null。</summary>
        public static float[]? ReadScreenPlane(byte[]? file)
        {
            if (file == null || file.Length != 12 + ScreenPlaneBodyLength) return null;
            if (BitConverter.ToInt32(file, 0) != Magic || BitConverter.ToInt32(file, 4) != FormatVersion ||
                BitConverter.ToInt32(file, 8) != ScreenPlaneBodyLength) return null;
            var v = new float[9];
            for (int i = 0; i < 9; i++) v[i] = BitConverter.ToSingle(file, 12 + i * 4);
            return v;
        }

        /// <summary>
        /// 今の screenplane.setpm を型にして、幅・高さだけ違う画面の screenplane.setpm を作る。
        /// 取り付け位置(下の辺の高さと奥行き)と傾きは今の値を引き継ぐ(実際とのずれはアプリの較正で吸収する前提)。
        /// 左右はアイトラッカーが画面の真ん中に付いているとする。
        /// </summary>
        public static byte[] BuildScreenPlane(byte[] template, double widthMm, double heightMm)
        {
            if (!(widthMm > 0) || !(heightMm > 0)) throw new ArgumentOutOfRangeException(nameof(widthMm), "画面の大きさが不正です。");
            float[] v = ReadScreenPlane(template)
                ?? throw new FormatException("Tobii の screenplane.setpm が想定と違う形です(Tobii の更新で変わった可能性)。");
            double y0 = v[1], z0 = v[2];
            double dy = v[4] - v[1], dz = v[5] - v[2];
            double len = Math.Sqrt(dy * dy + dz * dz);
            double uy = 1, uz = 0;   // 型が壊れていたら、まっすぐ立っているとする
            if (len > 1e-6) { uy = dy / len; uz = dz / len; }
            double x = widthMm / 2, y1 = y0 + heightMm * uy, z1 = z0 + heightMm * uz;
            float[] n = { (float)-x, (float)y0, (float)z0, (float)-x, (float)y1, (float)z1, (float)x, (float)y1, (float)z1 };

            var result = new byte[template.Length];
            Array.Copy(template, result, 12);
            for (int i = 0; i < 9; i++) BitConverter.GetBytes(n[i]).CopyTo(result, 12 + i * 4);
            return result;
        }

        /// <summary>
        /// engine.trackingSpaces.txt(控え)の、そのアイトラッカーの割り当て先と、画面の大きさを書き換える。
        /// アイトラッカーと画面の組み合わせの取り付け位置が無ければ、ずれ 0 で足す。
        /// </summary>
        public static string UpdateTrackingSpaces(string json, string trackerUrl, string instanceId, double widthMm, double heightMm)
        {
            JsonNode root = JsonNode.Parse(json) ?? throw new FormatException("engine.trackingSpaces.txt が空です。");
            JsonObject ts = Obj(Obj(root.AsObject(), "global"), "trackingSpaces");
            Obj(Obj(ts, "mappings"), trackerUrl)["primary"] = instanceId;
            Obj(Obj(ts, "spaces"), instanceId)["PhysicalMonitorSizeMm"] = new JsonObject { ["Width"] = widthMm, ["Height"] = heightMm };
            JsonObject geometries = Obj(ts, "geometries");
            string key = $"{trackerUrl} && {instanceId}";
            if (geometries[key] == null)
                geometries[key] = new JsonObject
                {
                    ["ExternalOffsetMm"] = new JsonObject { ["X"] = 0.0, ["Y"] = 0.0, ["Z"] = 0.0 },
                    ["Rotation"] = "1",
                };
            string text = root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                IndentSize = 2,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            return text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        private static JsonObject Obj(JsonObject parent, string name)
        {
            if (parent[name] is JsonObject o) return o;
            var created = new JsonObject();
            parent[name] = created;
            return created;
        }

        /// <summary>engine.commonSettings.txt から、最後につないだアイトラッカーの URL(tobii-prp://...)。無ければ null。</summary>
        public static string? LastConnectedTracker(string? commonSettingsJson)
        {
            if (string.IsNullOrWhiteSpace(commonSettingsJson)) return null;
            try
            {
                return JsonNode.Parse(commonSettingsJson)?["global"]?["trackers"]?["lastConnected"]?["url"]?.GetValue<string>();
            }
            catch (Exception) { return null; }
        }

        /// <summary>「tobii-prp://IS5FF-100204608971」から製造番号(フォルダ名)を取る。</summary>
        public static string? SerialFromTrackerUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            int i = url.IndexOf("://", StringComparison.Ordinal);
            string s = i >= 0 ? url.Substring(i + 3) : url;
            return s.Trim('/').Length > 0 ? s.Trim('/') : null;
        }

        /// <summary>
        /// 管理者として実行する PowerShell の台本。Tobii のサービスを止め、今のファイルを控えに写し、
        /// 新しいファイルを置いて、サービスを起こし直す。どこかで失敗したら控えから戻して 1 で終わる。
        /// </summary>
        public static string BuildSwitchScript(string runtimeDir, string interactionDir, string stagedDir, string backupDir, string logPath)
        {
            static string Q(string s) => "'" + s.Replace("'", "''") + "'";
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$rt = {Q(runtimeDir)}");
            sb.AppendLine($"$ui = {Q(interactionDir)}");
            sb.AppendLine($"$src = {Q(stagedDir)}");
            sb.AppendLine($"$bak = {Q(backupDir)}");
            sb.AppendLine($"$log = {Q(logPath)}");
            sb.AppendLine("$svc = @(Get-Service | Where-Object { $_.Name -like '*Tobii*' -or $_.DisplayName -like '*Tobii*' })");
            sb.AppendLine("$wasRunning = @($svc | Where-Object Status -eq 'Running')");
            sb.AppendLine("function Stop-Tobii { $wasRunning | Stop-Service -Force; Get-Process | Where-Object { $_.ProcessName -like 'Tobii*' } | Stop-Process -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 2 }");
            sb.AppendLine("function Start-Tobii { $wasRunning | Start-Service }");
            sb.AppendLine("try {");
            sb.AppendLine("  Stop-Tobii");
            sb.AppendLine("  New-Item -ItemType Directory -Force -Path $bak | Out-Null");
            sb.AppendLine("  Copy-Item (Join-Path $rt 'displayinfo.setpm'), (Join-Path $rt 'screenplane.setpm') $bak -Force");
            sb.AppendLine("  if (Test-Path (Join-Path $ui 'engine.trackingSpaces.txt')) { Copy-Item (Join-Path $ui 'engine.trackingSpaces.txt') $bak -Force }");
            sb.AppendLine("  Copy-Item (Join-Path $src 'displayinfo.setpm'), (Join-Path $src 'screenplane.setpm') $rt -Force");
            sb.AppendLine("  Copy-Item (Join-Path $src 'engine.trackingSpaces.txt') $ui -Force");
            sb.AppendLine("  Start-Tobii");
            sb.AppendLine("  'ok' | Out-File -Encoding utf8 $log");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  $msg = $_.Exception.Message");
            sb.AppendLine("  try {");
            sb.AppendLine("    if (Test-Path (Join-Path $bak 'displayinfo.setpm')) { Copy-Item (Join-Path $bak 'displayinfo.setpm'), (Join-Path $bak 'screenplane.setpm') $rt -Force }");
            sb.AppendLine("    if (Test-Path (Join-Path $bak 'engine.trackingSpaces.txt')) { Copy-Item (Join-Path $bak 'engine.trackingSpaces.txt') $ui -Force }");
            sb.AppendLine("  } catch { $msg += ' / 元に戻すのにも失敗: ' + $_.Exception.Message }");
            sb.AppendLine("  try { Start-Tobii } catch { }");
            sb.AppendLine("  ('error: ' + $msg) | Out-File -Encoding utf8 $log");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }
    }
}
