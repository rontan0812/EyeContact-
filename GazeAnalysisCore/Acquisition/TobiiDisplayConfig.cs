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

        // ---------------- 管理者の許可を初回だけにする仕組み ----------------
        // Tobii の大元の設定(ProgramData)の書き換えと Tobii のサービスの再起動には管理者の権限が要る。
        // 毎回 UAC を出さないよう、初回だけ管理者の許可をもらって「SYSTEM で動く Windows のタスク」を登録し、
        // 2 回目からは利用者がそのタスクを起こすだけにする(Tobii Experience が Tobii のサービスに頼むのと同じ形)。
        // タスクにできることは、依頼のファイルを厳しく確かめたうえで Tobii の画面設定ファイル 2 つを差し替え、
        // Tobii のサービスを起動し直すことだけ。書き込む先は利用者には選ばせない。

        /// <summary>タスクの場所(タスク スケジューラ)。</summary>
        public const string SwitchTaskPath = @"\EyeContact\";
        /// <summary>タスクの名前。</summary>
        public const string SwitchTaskName = "TobiiDisplaySwitch";
        /// <summary>ProgramData の下の作業場所。request に依頼を置き、status\result.txt に結果が出る。</summary>
        public const string SwitchBaseRelative = @"EyeContact\TobiiDisplay";

        /// <summary>改行をそろえる(書いたものと置いてあるものを比べるため)。</summary>
        public static string NormalizeScript(string s) => s.Replace("\r\n", "\n").TrimStart('﻿').Trim();

        /// <summary>
        /// タスクが SYSTEM で動かすスクリプト(引数なし。ProgramData\EyeContact\TobiiDisplay\switch.ps1 に置く)。
        /// request の id.txt・serial.txt・displayinfo.setpm・screenplane.setpm を読み、status\result.txt に「番号 ok」か「番号 error: 理由」を書く。
        /// </summary>
        public const string ServiceScript = """
# EyeContact: Tobii の画面設定を差し替える(Windows のタスクから SYSTEM で動く)。
# 依頼は利用者が request に置く。中身を厳しく確かめ、書き込む先は Tobii の画面設定ファイル 2 つだけに限る。
$ErrorActionPreference = 'Stop'
$base = Join-Path $env:ProgramData 'EyeContact\TobiiDisplay'
$req = Join-Path $base 'request'
$work = Join-Path $base 'work'
$status = Join-Path $base 'status\result.txt'
$rtRoot = Join-Path $env:ProgramData 'Tobii\Tobii Platform Runtime'
$names = @('displayinfo.setpm', 'screenplane.setpm')
$id = 'unknown'
$wasRunning = @()
$rt = $null
$bak = $null
$replacing = $false

function Read-Request([string]$name) {
  $item = Get-Item -LiteralPath (Join-Path $req $name) -Force
  if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "$name が普通のファイルではありません" }
  if ($item.Length -gt 4096) { throw "$name が大きすぎます" }
  $bytes = [IO.File]::ReadAllBytes($item.FullName)
  [IO.File]::WriteAllBytes((Join-Path $work $name), $bytes)
  return ,$bytes
}

# 見出し(4, 1, 本文の長さ)と全体の長さが、今あるファイルと同じか。
function Test-SameShape([byte[]]$new, [byte[]]$cur) {
  if ($cur.Length -lt 12 -or $new.Length -ne $cur.Length) { return $false }
  for ($i = 0; $i -lt 12; $i++) { if ($new[$i] -ne $cur[$i]) { return $false } }
  return ([BitConverter]::ToInt32($cur, 0) -eq 4) -and ([BitConverter]::ToInt32($cur, 4) -eq 1) -and ([BitConverter]::ToInt32($cur, 8) -eq ($cur.Length - 12))
}

try {
  if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
  New-Item -ItemType Directory -Path $work | Out-Null

  $idText = [Text.Encoding]::ASCII.GetString((Read-Request 'id.txt')).Trim()
  if ($idText -notmatch '^[0-9a-f]{32}$') { throw '依頼の番号の形が違います' }
  $id = $idText
  $serial = [Text.Encoding]::ASCII.GetString((Read-Request 'serial.txt')).Trim()
  if ($serial -notmatch '^[A-Za-z0-9_-]{1,64}$') { throw 'アイトラッカーの番号の形が違います' }
  $rt = Get-ChildItem -LiteralPath $rtRoot -Directory | ForEach-Object { Join-Path $_.FullName $serial } |
    Where-Object { Test-Path -LiteralPath (Join-Path $_ 'displayinfo.setpm') } | Select-Object -First 1
  if (-not $rt) { throw "アイトラッカー $serial の設定フォルダが見つかりません" }

  $di = Read-Request 'displayinfo.setpm'
  $sp = Read-Request 'screenplane.setpm'
  if (-not (Test-SameShape $di ([IO.File]::ReadAllBytes((Join-Path $rt 'displayinfo.setpm'))))) { throw 'displayinfo.setpm の形が今のファイルと違います' }
  if (-not (Test-SameShape $sp ([IO.File]::ReadAllBytes((Join-Path $rt 'screenplane.setpm'))))) { throw 'screenplane.setpm の形が今のファイルと違います' }
  for ($i = 12; $i -lt $di.Length; $i++) {
    $b = $di[$i]
    if ($b -ne 0 -and ($b -lt 0x20 -or $b -gt 0x7E)) { throw 'displayinfo.setpm に使えない文字があります' }
  }
  for ($i = 12; $i -lt $sp.Length; $i += 4) {
    $v = [BitConverter]::ToSingle($sp, $i)
    if ([float]::IsNaN($v) -or [Math]::Abs($v) -gt 5000) { throw 'screenplane.setpm の値が範囲外です' }
  }

  $svc = @(Get-Service | Where-Object { $_.Name -like '*Tobii*' -or $_.DisplayName -like '*Tobii*' })
  $wasRunning = @($svc | Where-Object Status -eq 'Running')
  $wasRunning | Stop-Service -Force
  Get-Process | Where-Object { $_.ProcessName -like 'Tobii*' } | Stop-Process -Force -ErrorAction SilentlyContinue
  Start-Sleep -Seconds 2

  $bak = Join-Path $base ('backup\' + $serial)
  New-Item -ItemType Directory -Force -Path $bak | Out-Null
  foreach ($n in $names) { Copy-Item -LiteralPath (Join-Path $rt $n) -Destination $bak -Force }
  $replacing = $true
  foreach ($n in $names) { Copy-Item -LiteralPath (Join-Path $work $n) -Destination $rt -Force }

  $wasRunning | Start-Service
  Set-Content -LiteralPath $status -Value "$id ok" -Encoding UTF8
  exit 0
} catch {
  $msg = $_.Exception.Message
  if ($replacing) {
    try { foreach ($n in $names) { Copy-Item -LiteralPath (Join-Path $bak $n) -Destination $rt -Force } }
    catch { $msg += ' / 元に戻すのにも失敗: ' + $_.Exception.Message }
  }
  try { $wasRunning | Start-Service } catch { }
  try { Set-Content -LiteralPath $status -Value ("$id error: " + $msg) -Encoding UTF8 } catch { }
  exit 1
}
""";

        /// <summary>
        /// 初回だけ管理者として動かす準備のスクリプト。引数: -Src(置く switch.ps1 の元)、-Log(結果を書くファイル)。
        /// 作業場所を作って権限を絞り(利用者は request にファイルを置けるだけ)、switch.ps1 を置き、タスクを登録する。
        /// </summary>
        public const string InstallScript = """
# EyeContact: Tobii の画面設定を切り替えるタスクを登録する(初回だけ、管理者として動く)。
param([Parameter(Mandatory = $true)][string]$Src, [Parameter(Mandatory = $true)][string]$Log)
$ErrorActionPreference = 'Stop'
try {
  $root = Join-Path $env:ProgramData 'EyeContact'
  $base = Join-Path $root 'TobiiDisplay'
  foreach ($d in $root, $base) {
    if ((Test-Path -LiteralPath $d) -and ((Get-Item -LiteralPath $d -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "$d がリンクになっています" }
  }
  foreach ($d in $root, $base, (Join-Path $base 'request'), (Join-Path $base 'status'), (Join-Path $base 'backup')) {
    New-Item -ItemType Directory -Force -Path $d | Out-Null
  }
  # 前の版の switch.ps1 は、権限や使用中で上書きできないことがある(「アクセスが拒否されました」)。
  # 毎回新しい名前で置き、その名前を current.txt に書く(タスクもその名前を指す)。古いものは消せれば消す。
  $name = 'switch_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.ps1'
  $dest = Join-Path $base $name
  Copy-Item -LiteralPath $Src -Destination $dest -Force
  # 前の版で権限が壊れた current.txt は、管理者でも書き換えられない(「アクセスが拒否されました」)。
  # 持ち主を管理者にして権限を戻し、消してから作り直す。
  $pointer = Join-Path $base 'current.txt'
  if (Test-Path -LiteralPath $pointer) {
    & takeown.exe /F $pointer /A | Out-Null
    & icacls.exe $pointer /reset /Q | Out-Null
    try { (Get-Item -LiteralPath $pointer -Force).Attributes = 'Normal' } catch { }
    Remove-Item -LiteralPath $pointer -Force -ErrorAction SilentlyContinue
  }
  Set-Content -LiteralPath $pointer -Value $name -Encoding ASCII -Force
  Get-ChildItem -LiteralPath $base -Filter 'switch*.ps1' -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -ne $name } |
    ForEach-Object {
      try {
        & takeown.exe /F $_.FullName /A | Out-Null
        & icacls.exe $_.FullName /reset /Q | Out-Null
        $_.Attributes = 'Normal'
        Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop
      } catch { }
    }

  # 持ち主を管理者にし、SYSTEM と管理者だけが書ける・ログオンした利用者は読むだけにする。
  & icacls.exe $root /setowner '*S-1-5-32-544' /T /C /Q | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "持ち主を変えられませんでした (icacls $LASTEXITCODE)" }
  # 権限は一番上のフォルダにだけ付け、中のフォルダ・ファイルはそれを受け継がせる。
  # (/T で中のファイルにまで (OI)(CI) を直接付けると、ファイルが誰にも読めない・書けない権限になることがあった。)
  & icacls.exe $root /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-11:(OI)(CI)RX' /C /Q | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "権限を設定できませんでした (icacls $LASTEXITCODE)" }
  Get-ChildItem -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object {
    & icacls.exe $_.FullName /reset /C /Q | Out-Null
  }
  # request だけは、利用者が中にファイルを置ける(request のフォルダそのものは消せない)。
  & icacls.exe (Join-Path $base 'request') /grant '*S-1-5-11:(OI)(CI)(IO)M' '*S-1-5-11:(WD,AD)' /C /Q | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "request の権限を設定できませんでした (icacls $LASTEXITCODE)" }

  $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ('-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $dest + '"')
  $principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
  $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 2) -MultipleInstances IgnoreNew
  Register-ScheduledTask -TaskPath '\EyeContact\' -TaskName 'TobiiDisplaySwitch' -Action $action -Principal $principal -Settings $settings -Force | Out-Null

  # ログオンした利用者がタスクを起こせるようにする(読む・実行するだけ。変えることはできない)。
  $sch = New-Object -ComObject Schedule.Service
  $sch.Connect()
  $task = $sch.GetFolder('\EyeContact').GetTask('TobiiDisplaySwitch')
  $task.SetSecurityDescriptor('D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;AU)', 0)

  Set-Content -LiteralPath $Log -Value 'ok' -Encoding UTF8
  exit 0
} catch {
  try { Set-Content -LiteralPath $Log -Value ('error: ' + $_.Exception.Message) -Encoding UTF8 } catch { }
  exit 1
}
""";

    }
}
