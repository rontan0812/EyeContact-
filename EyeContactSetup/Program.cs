using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContactSetup
{
    /// <summary>
    /// Tobii Experience に同意しないまま Eye Tracker 5 を使えるようにする(新しい PC で 1 回だけ、管理者として動かす)。
    /// 手順と根拠は <see cref="TobiiSetup"/> の説明を参照。ここは Windows とのやりとりだけ。
    ///
    /// 引数(どれも省略できる):
    ///   --tilt 度    画面の傾き。既定 20(ノート PC。Tobii の既定値)。まっすぐ立てた外付けモニターは 0。
    ///   --width mm --height mm   画面の大きさ。モニターから読めないときだけ使う。
    ///   --yes        確認を出さずに進める。
    ///   --no-wait    終わったあと Enter を待たない。
    /// </summary>
    internal static class Program
    {
        private const string ServiceName = "Tobii Service";
        private const string DbFileName = "platform_runtime_database.db";

        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch (IOException) { }
            int code;
            try { code = Run(args); }
            catch (Exception ex)
            {
                Error("予期しないエラーで止まりました: " + ex.Message);
                code = 1;
            }
            if (!args.Contains("--no-wait"))
            {
                Console.WriteLine();
                Console.WriteLine("Enter キーで閉じます。");
                Console.ReadLine();
            }
            return code;
        }

        private static int Run(string[] args)
        {
            Console.WriteLine("EyeContact: Eye Tracker 5 の初期設定(Tobii Experience の同意なしで使えるようにします)");
            Console.WriteLine(new string('-', 60));

            if (!IsAdministrator())
            {
                Error("管理者として動いていません。EyeContactSetup.exe を右クリック →「管理者として実行」で開いてください。");
                return 1;
            }

            double tilt = NumberArg(args, "--tilt") ?? TobiiSetup.DefaultTiltDeg;
            double? widthArg = NumberArg(args, "--width"), heightArg = NumberArg(args, "--height");

            // 1. Tobii のランタイム(ドライバーと一緒に Windows Update が入れる)
            string? state = ServiceStatus();
            if (state == null)
            {
                Error("Tobii のランタイム(Tobii Service)が入っていません。\n" +
                      "  Eye Tracker 5 を USB につなぎ、Windows Update がドライバーとランタイムを入れ終わるのを待ってから、もう一度開いてください。\n" +
                      "  (Tobii Experience の同意画面が出ても「同意」は押さずに閉じてください。)");
                return 1;
            }
            Info($"Tobii Service: {state}");

            // 2. アイトラッカーの設定フォルダ(ランタイムが ET5 をつないだときに作る)
            string runtimeRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Tobii", "Tobii Platform Runtime");
            string? serialDir = FindSerialDir(runtimeRoot);
            if (serialDir == null)
            {
                Error($"アイトラッカーの設定フォルダが見つかりません({runtimeRoot} の下)。\n" +
                      "  Eye Tracker 5 をつないで 1 分ほど待ってから、もう一度開いてください。");
                return 1;
            }
            string modelDir = Path.GetDirectoryName(serialDir)!;
            Info($"アイトラッカー: {Path.GetFileName(serialDir)}(機種フォルダ {Path.GetFileName(modelDir)})");

            // 3. 同梱の platform_runtime_database.db
            string dbSource = Path.Combine(AppContext.BaseDirectory, "TobiiSetupData", DbFileName);
            if (!File.Exists(dbSource))
            {
                Error($"{dbSource} がありません。\n" +
                      "  同意して画面設定を済ませた PC の ProgramData\\Tobii\\Tobii Platform Runtime\\<機種>\\" + DbFileName +
                      " を、EyeContactSetup.exe の横の TobiiSetupData フォルダに置いてください(README 参照)。");
                return 1;
            }

            // 4. 画面(初めは本体の画面に固定。EyeContact の中であとから切り替えられる)
            var monitor = FindTargetMonitor();
            if (monitor == null)
            {
                Error("画面の ID を Windows から取れませんでした。");
                return 1;
            }
            var edid = TobiiDisplayConfig.ParseEdid(ReadEdid(monitor.Value.InstanceId));
            if (edid == null)
            {
                Error($"画面の情報(EDID)を読めませんでした: {monitor.Value.InstanceId}");
                return 1;
            }
            double? w = widthArg ?? edid.WidthMm, h = heightArg ?? edid.HeightMm;
            if (w == null || h == null)
            {
                Error("画面の大きさが分かりませんでした。--width と --height(mm)を付けて開き直してください。");
                return 1;
            }

            byte[] displayInfo = TobiiSetup.NewDisplayInfo(monitor.Value.InstanceId, edid.EId);
            byte[] screenPlane = TobiiSetup.NewScreenPlane(w.Value, h.Value, tilt);

            Console.WriteLine();
            Console.WriteLine("次の内容で設定します。");
            Console.WriteLine($"  画面        : {monitor.Value.Name}  {monitor.Value.InstanceId}{(monitor.Value.IsInternal ? "(本体の画面)" : "(主モニター。本体の画面が見つからなかったため)")}");
            Console.WriteLine($"  大きさ      : {w.Value:0} × {h.Value:0} mm、傾き {tilt:0.#} 度");
            Console.WriteLine($"  書き込む先  : {modelDir}");
            Console.WriteLine("  Tobii Service を数秒止めます。元のファイルは控えに残します。");
            if (!args.Contains("--yes"))
            {
                Console.Write("続けますか? [y/N] ");
                string? answer = Console.ReadLine();
                if (!string.Equals(answer?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
                {
                    Info("取りやめました(何も変えていません)。");
                    return 1;
                }
            }

            // 5. 止める → 控え → 書き込む → 起動
            Info("Tobii Service を止めています…");
            if (!SetService("Stop", "Stopped"))
            {
                Error("Tobii Service を止められませんでした(何も変えていません)。");
                return 1;
            }

            string backup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "EyeContact", "TobiiSetupBackup", DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
            try
            {
                Directory.CreateDirectory(backup);
                CopyIfExists(Path.Combine(modelDir, DbFileName), backup);
                CopyIfExists(Path.Combine(serialDir, "displayinfo.setpm"), backup);
                CopyIfExists(Path.Combine(serialDir, "screenplane.setpm"), backup);

                File.Copy(dbSource, Path.Combine(modelDir, DbFileName), overwrite: true);
                File.WriteAllBytes(Path.Combine(serialDir, "displayinfo.setpm"), displayInfo);
                File.WriteAllBytes(Path.Combine(serialDir, "screenplane.setpm"), screenPlane);
            }
            catch (Exception ex)
            {
                Error("書き込めませんでした: " + ex.Message + $"\n  元のファイルは {backup} にあります。");
                SetService("Start", "Running");
                return 1;
            }
            Info($"書き込みました(元のファイルの控え: {backup})。");

            DateTime since = DateTime.Now.AddSeconds(-1);
            Info("Tobii Service を起動しています…");
            if (!SetService("Start", "Running"))
            {
                Error("Tobii Service を起動できませんでした。PC を再起動してから EyeContact で視線を確かめてください。");
                return 1;
            }

            // 6. ランタイムが画面設定を読み込んだかをログで確かめる
            Info("画面設定が読み込まれたかを確かめています(最大 90 秒)…");
            string log = Path.Combine(modelDir, "pr_log0.txt");
            var result = TobiiSetup.ScreenPlaneLoad.NotYet;
            var until = DateTime.Now.AddSeconds(90);
            while (DateTime.Now < until)
            {
                result = TobiiSetup.CheckLog(TobiiSetup.ReadSharedLines(log), since);
                if (result != TobiiSetup.ScreenPlaneLoad.NotYet) break;
                Thread.Sleep(1000);
            }

            Console.WriteLine();
            switch (result)
            {
                case TobiiSetup.ScreenPlaneLoad.Restored:
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine("完了しました。Tobii のランタイムが画面設定を読み込みました。");
                    Console.ResetColor();
                    Console.WriteLine("EyeContact を開いて、視線が取れるか確かめてください。");
                    return 0;
                case TobiiSetup.ScreenPlaneLoad.Default:
                    Error("Tobii のランタイムが画面設定を読み込みませんでした(既定の画面を使っています)。\n" +
                          "  同梱の " + DbFileName + " が、このランタイムの版や、このアイトラッカーに合っていない可能性があります。\n" +
                          $"  元のファイルは {backup} にあります。");
                    return 2;
                default:
                    Error("90 秒待っても、ランタイムがアイトラッカーを読み込んだ記録が出ませんでした。\n" +
                          "  Eye Tracker 5 がつながっているか確かめて、つなぎ直してから EyeContact で視線を確かめてください。\n" +
                          $"  (記録: {log})");
                    return 2;
            }
        }

        // ---------------- アイトラッカーの設定フォルダ ----------------

        /// <summary>…\Tobii Platform Runtime\&lt;機種&gt;\&lt;製造番号&gt; のうち、一番新しいもの。無ければ null。</summary>
        private static string? FindSerialDir(string runtimeRoot)
        {
            if (!Directory.Exists(runtimeRoot)) return null;
            return Directory.GetDirectories(runtimeRoot)
                .SelectMany(Directory.GetDirectories)
                .Where(d => TobiiSetup.LooksLikeSerialFolder(Path.GetFileName(d)))
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }

        private static void CopyIfExists(string path, string destDir)
        {
            if (File.Exists(path)) File.Copy(path, Path.Combine(destDir, Path.GetFileName(path)), overwrite: true);
        }

        // ---------------- Tobii Service ----------------

        /// <summary>Tobii Service の状態(Running など)。入っていなければ null。</summary>
        private static string? ServiceStatus()
        {
            var (code, output) = PowerShell($"(Get-Service -Name '{ServiceName}' -ErrorAction Stop).Status.ToString()");
            return code == 0 && output.Length > 0 ? output : null;
        }

        /// <summary>Tobii Service を止める/起動する(Stop/Start)。<paramref name="want"/> の状態になれば true。</summary>
        private static bool SetService(string verb, string want)
        {
            // Stop-Service は依存するサービスも止めるよう -Force を付ける(Start-Service には無い)。
            string force = verb == "Stop" ? " -Force" : "";
            PowerShell($"{verb}-Service -Name '{ServiceName}'{force} -ErrorAction SilentlyContinue");
            var until = DateTime.Now.AddSeconds(30);
            while (DateTime.Now < until)
            {
                if (string.Equals(ServiceStatus(), want, StringComparison.OrdinalIgnoreCase)) return true;
                Thread.Sleep(500);
            }
            return false;
        }

        private static (int Code, string Output) PowerShell(string command)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-Command", command }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe を起動できませんでした。");
            string output = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, output.Trim());
        }

        // ---------------- 画面 ----------------

        private readonly record struct TargetMonitor(string InstanceId, string Name, bool IsInternal);

        /// <summary>本体(内蔵)の画面。無ければ主モニター。どちらも取れなければ null。</summary>
        private static TargetMonitor? FindTargetMonitor()
        {
            try
            {
                foreach (var (path, name, isInternal) in ActiveTargets())
                {
                    if (!isInternal) continue;
                    string? id = TobiiDisplayConfig.InstanceIdFromInterfacePath(path);
                    if (id != null) return new TargetMonitor(id, name, true);
                }
            }
            catch (Exception) { }

            string? primary = PrimaryMonitorInstanceId(out string primaryName);
            return primary == null ? null : new TargetMonitor(primary, primaryName, false);
        }

        /// <summary>今映っている画面ごとの「\\?\DISPLAY#…」・名前・本体の画面か。</summary>
        private static List<(string Path, string Name, bool IsInternal)> ActiveTargets()
        {
            var list = new List<(string, string, bool)>();
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0) return list;
            var paths = new DISPLAYCONFIG_PATH_INFO[np];
            var modes = new DISPLAYCONFIG_MODE_INFO[nm];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return list;
            for (int i = 0; i < np; i++)
            {
                var req = new DISPLAYCONFIG_TARGET_DEVICE_NAME
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                    adapterId = paths[i].targetInfo.adapterId,
                    id = paths[i].targetInfo.id,
                };
                if (DisplayConfigGetDeviceInfo(ref req) != 0) continue;
                uint tech = paths[i].targetInfo.outputTechnology;
                bool isInternal = tech == OUTPUT_INTERNAL || tech == OUTPUT_DISPLAYPORT_EMBEDDED || tech == OUTPUT_UDI_EMBEDDED;
                list.Add((req.monitorDevicePath ?? "", req.monitorFriendlyDeviceName ?? "", isInternal));
            }
            return list;
        }

        /// <summary>主モニターの ID(DISPLAY\型番\インスタンス)。</summary>
        private static string? PrimaryMonitorInstanceId(out string name)
        {
            name = "";
            var adapter = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            for (uint i = 0; EnumDisplayDevices(null, i, ref adapter, 0); i++)
            {
                if ((adapter.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0)
                {
                    var mon = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                    for (uint j = 0; EnumDisplayDevices(adapter.DeviceName, j, ref mon, EDD_GET_DEVICE_INTERFACE_NAME); j++)
                    {
                        if ((mon.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0)
                        {
                            string? id = TobiiDisplayConfig.InstanceIdFromInterfacePath(mon.DeviceID);
                            if (id != null) { name = mon.DeviceString ?? ""; return id; }
                        }
                        mon = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                    }
                }
                adapter = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            }
            return null;
        }

        /// <summary>画面の EDID(レジストリの Device Parameters\EDID)。読めなければ null。</summary>
        private static byte[]? ReadEdid(string instanceId)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(TobiiDisplayConfig.RegistryEnumPath(instanceId) + @"\Device Parameters");
                return key?.GetValue("EDID") as byte[];
            }
            catch (Exception) { return null; }
        }

        // ---------------- 小物 ----------------

        private static bool IsAdministrator()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        private static double? NumberArg(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            if (i < 0 || i + 1 >= args.Length) return null;
            return double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
        }

        private static void Info(string message) => Console.WriteLine(message);

        private static void Error(string message)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine(message);
            Console.ResetColor();
        }

        // ---------------- Win32 ----------------

        private const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
        private const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
        private const uint OUTPUT_INTERNAL = 0x80000000;
        private const uint OUTPUT_DISPLAYPORT_EMBEDDED = 11;
        private const uint OUTPUT_UDI_EMBEDDED = 13;
        private const uint EDD_GET_DEVICE_INTERFACE_NAME = 0x1;
        private const int DISPLAY_DEVICE_ACTIVE = 0x1;
        private const int DISPLAY_DEVICE_PRIMARY_DEVICE = 0x4;

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_SOURCE_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate;
            public uint scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        /// <summary>中身は使わない(大きさだけ合わせる。Windows の定義は 64 バイト)。</summary>
        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct DISPLAYCONFIG_MODE_INFO
        {
            [FieldOffset(0)] public uint infoType;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            public uint type;
            public uint size;
            public LUID adapterId;
            public uint id;
            public uint flags;
            public uint outputTechnology;
            public ushort edidManufactureId;
            public ushort edidProductCodeId;
            public uint connectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
            ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplayDevices(string? device, uint devNum, ref DISPLAY_DEVICE displayDevice, uint flags);
    }
}
