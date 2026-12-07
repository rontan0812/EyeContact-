using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>
    /// アプリで選んだ Eye Tracker 5 のモニタに、Tobii 側の画面設定も合わせる(Tobii Experience を開かずに)。
    /// Tobii の大元の設定(ProgramData)の書き換えは、初回だけ管理者の許可をもらって登録した Windows のタスクに任せる
    /// (2 回目からは UAC が出ない。仕組みは <see cref="TobiiDisplayConfig.ServiceScript"/> の説明を参照)。
    /// ファイルの組み立ては <see cref="TobiiDisplayConfig"/>(テスト済み)、ここは Windows とのやりとりだけ。
    /// </summary>
    public static class TobiiDisplaySync
    {
        private static string RuntimeRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Tobii", "Tobii Platform Runtime");

        private static string InteractionDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tobii", "Tobii Interaction");

        private static string SwitchBase =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), TobiiDisplayConfig.SwitchBaseRelative);

        private static string WorkRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeContact", "tobii_display");

        /// <summary>
        /// Tobii の画面設定がそのモニタでなければ、利用者に確かめてから書き換える。結果の文を返す(すでに合っていればその旨の文)。
        /// 失敗してもアプリは止めない(Tobii Experience で手で合わせればよい)。
        /// </summary>
        public static async Task<string?> EnsureAsync(Window owner, ScreenMonitor monitor)
        {
            Plan plan;
            try
            {
                var p = MakePlan(monitor, out string? reason);
                if (p == null) return reason;
                plan = p;
            }
            catch (Exception ex)
            {
                return "Tobii の画面設定を調べられませんでした: " + ex.Message;
            }
            if (plan.AlreadyMatches) return "Tobii の画面設定も、このモニタになっています。";

            if (MessageBox.Show(owner,
                    "Tobii の画面設定(Eye Tracker 5 が追跡する画面)が、選んだモニタと違います。\n" +
                    "Tobii の設定もこのモニタに合わせます。\n\n" +
                    "・数秒間 Eye Tracker 5 が止まります(Tobii Experience の画面も閉じます)。\n" +
                    "・元の設定は控えに残します。",
                    "Tobii の画面設定を合わせる", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
                return "Tobii の画面設定は変えませんでした。視線がずれる場合は Tobii Experience で画面を選び直してください。";

            try
            {
                return await ApplyAsync(owner, plan);
            }
            catch (Exception ex)
            {
                return "Tobii の画面設定を変えられませんでした: " + ex.Message;
            }
        }

        private sealed record Plan(
            string RuntimeDir, string TrackerUrl, string InstanceId, bool AlreadyMatches,
            byte[] DisplayInfo, byte[] ScreenPlane, string TrackingSpaces);

        /// <summary>書き込む中身を用意する(まだ何も書かない)。用意できなければ null と理由。</summary>
        private static Plan? MakePlan(ScreenMonitor monitor, out string? reason)
        {
            reason = null;
            string? instanceId = InstanceIdOf(monitor.DeviceName);
            if (instanceId == null) { reason = "モニタの ID を Windows から取れなかったので、Tobii の画面設定は変えていません。"; return null; }

            string? trackerDir = FindTrackerDir(out string? trackerUrl);
            if (trackerDir == null || trackerUrl == null)
            {
                reason = "Tobii の設定のフォルダが見つからなかったので、Tobii の画面設定は変えていません(Tobii Experience で一度、画面を設定してください)。";
                return null;
            }

            byte[] displayInfo = File.ReadAllBytes(Path.Combine(trackerDir, "displayinfo.setpm"));
            byte[] screenPlane = File.ReadAllBytes(Path.Combine(trackerDir, "screenplane.setpm"));
            string? current = TobiiDisplayConfig.ReadDisplayInfoId(displayInfo);
            if (current == null) { reason = "Tobii の設定ファイルの形が想定と違うので、Tobii の画面設定は変えていません。"; return null; }
            if (string.Equals(current, instanceId, StringComparison.OrdinalIgnoreCase))
                return new Plan(trackerDir, trackerUrl, instanceId, true, displayInfo, screenPlane, "");

            var edid = TobiiDisplayConfig.ParseEdid(ReadEdid(instanceId));
            if (edid == null) { reason = "モニタの情報(EDID)を読めなかったので、Tobii の画面設定は変えていません。"; return null; }
            double? w = edid.WidthMm, h = edid.HeightMm;
            if (w == null || h == null)
            {
                reason = "モニタの大きさが分からなかったので、Tobii の画面設定は変えていません。";
                return null;
            }

            string spacesPath = Path.Combine(InteractionDir, "engine.trackingSpaces.txt");
            string spaces = File.Exists(spacesPath) ? File.ReadAllText(spacesPath) : "{}";
            return new Plan(trackerDir, trackerUrl, instanceId, false,
                TobiiDisplayConfig.BuildDisplayInfo(displayInfo, instanceId, edid.EId),
                TobiiDisplayConfig.BuildScreenPlane(screenPlane, w.Value, h.Value),
                TobiiDisplayConfig.UpdateTrackingSpaces(spaces, trackerUrl, instanceId, w.Value, h.Value));
        }

        private static async Task<string> ApplyAsync(Window owner, Plan plan)
        {
            // 切り替えのタスクがまだ無い(または古い)なら、初回だけ管理者の許可をもらって用意する。
            if (!SwitchTaskReady())
            {
                string? setup = await SetupSwitchTaskAsync(owner);
                if (setup != null) return setup;
            }

            string? err = await RunSwitchTaskAsync(plan);
            if (err != null && err == RunFailed)
            {
                // タスクが消されていた等。もう一度だけ用意し直して試す。
                string? setup = await SetupSwitchTaskAsync(owner);
                if (setup != null) return setup;
                err = await RunSwitchTaskAsync(plan);
            }
            string note = _setupNote ?? "";
            _setupNote = null;
            if (err != null) return (err == RunFailed ? "Tobii の画面設定を切り替えるタスクを起動できませんでした。" : err) + note;

            // Tobii が起動時に上書きする控えだが、念のため同じ値にしておく(利用者のフォルダなので権限は要らない)。
            try { File.WriteAllText(Path.Combine(InteractionDir, "engine.trackingSpaces.txt"), plan.TrackingSpaces, new UTF8Encoding(false)); }
            catch (Exception) { }

            // 書き換わったかを確かめる。
            string? now = TobiiDisplayConfig.ReadDisplayInfoId(File.ReadAllBytes(Path.Combine(plan.RuntimeDir, "displayinfo.setpm")));
            if (!string.Equals(now, plan.InstanceId, StringComparison.OrdinalIgnoreCase))
                return "Tobii の画面設定を書き込みましたが、反映を確かめられませんでした。Tobii Experience で画面を確かめてください。" + note;
            // 視線の受け取りをつなぎ直す(つながりを作るときに画面の情報を読むので、そのままだと前の画面のまま)。
            // 出ている「視線を確かめる」も、前の画面のつもりで出しているので閉じる。
            CalibrationService.Shared.CloseGazeCheck();
            await Task.Run(() => Et5GazeStream.Shared.Reconnect());
            return "Tobii の画面設定もこのモニタに合わせました。視線の位置は「視線を確かめる」で確かめてください" +
                   "(取り付けの傾きは前の画面の値を使っています。ずれは較正で直ります)。";
        }


        private const string RunFailed = "\u0000run-failed";

        /// <summary>準備のあとに置いた物を確かめられなかったときの理由(結果の文の後ろに付ける)。</summary>
        private static string? _setupNote;

        /// <summary>切り替えのスクリプトが今の版で置いてあるか。</summary>
        private static bool SwitchTaskReady() => SwitchTaskProblem() == null;

        /// <summary>切り替えのスクリプトが今の版で置いてあるか。置いてあれば null、無ければどこが違うか。</summary>
        private static string? SwitchTaskProblem()
        {
            try
            {
                // 今のスクリプトの名前は current.txt にある(管理者だけが書ける)。前の版との互換で、無ければ switch.ps1。
                string pointer = Path.Combine(SwitchBase, "current.txt");
                string name = File.Exists(pointer) ? File.ReadAllText(pointer).Trim().TrimStart('\uFEFF') : "switch.ps1";
                if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "current.txt の名前が読めない";
                string path = Path.Combine(SwitchBase, name);
                if (!File.Exists(path)) return name + " が無い";
                if (!Directory.Exists(Path.Combine(SwitchBase, "request"))) return "request が無い";
                if (TobiiDisplayConfig.NormalizeScript(File.ReadAllText(path)) != TobiiDisplayConfig.NormalizeScript(TobiiDisplayConfig.ServiceScript))
                    return name + " の中身が今の版と違う";
                return null;
            }
            catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
        }

        /// <summary>初回の準備(管理者として 1 回)。できたら null、できなければ理由。</summary>
        private static async Task<string?> SetupSwitchTaskAsync(Window owner)
        {
            if (MessageBox.Show(owner,
                    "Tobii の画面設定を EyeContact から切り替えるための準備をします(この PC で最初の 1 回だけ)。\n\n" +
                    "・Windows の「このアプリがデバイスに変更を加えることを許可しますか?」が出るので「はい」を押してください。\n" +
                    "  管理者の権限が要ります。権限が無い場合は、PC の管理者に「はい」を押してもらってください。\n" +
                    "・Tobii の画面設定を差し替えるだけの Windows のタスク(EyeContact\\TobiiDisplaySwitch)を登録します。\n" +
                    "・次からは、モニタを切り替えるときに管理者の確認は出ません。",
                    "Tobii の画面切り替えの準備", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
                return "Tobii の画面設定は変えませんでした(準備を取りやめました)。";

            string work = Path.Combine(WorkRoot, "setup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            Directory.CreateDirectory(work);
            string src = Path.Combine(work, "switch.ps1");
            string install = Path.Combine(work, "install.ps1");
            string log = Path.Combine(work, "result.txt");
            // Windows PowerShell 5.1 が日本語を読み違えないよう、BOM 付き・CRLF で書く。
            File.WriteAllText(src, TobiiDisplayConfig.NormalizeScript(TobiiDisplayConfig.ServiceScript).Replace("\n", "\r\n") + "\r\n", new UTF8Encoding(true));
            File.WriteAllText(install, TobiiDisplayConfig.NormalizeScript(TobiiDisplayConfig.InstallScript).Replace("\n", "\r\n") + "\r\n", new UTF8Encoding(true));

            Process? p;
            try
            {
                p = Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{install}\" -Src \"{src}\" -Log \"{log}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return "管理者の確認で「いいえ」が選ばれたので、Tobii の画面設定は変えていません。";
            }
            if (p == null) return "Tobii の画面切り替えの準備を始められませんでした。";
            await p.WaitForExitAsync();
            string result = File.Exists(log) ? File.ReadAllText(log).Trim() : "";
            if (p.ExitCode != 0 || result != "ok")
                return "Tobii の画面切り替えの準備ができませんでした。" + (result.Length > 0 ? "\n" + result : "");
            // 準備は「ok」で終わっている。置いた物を読んで確かめられなくても(権限の付き方など)、タスクは登録済みなので先へ進む。
            // 確かめられなかった理由は記録に残す(次に同じ画面を切り替えるときにも準備がやり直される)。
            string? problem = SwitchTaskProblem();
            if (problem != null)
            {
                try { File.WriteAllText(Path.Combine(work, "verify.txt"), problem); } catch (Exception) { }
                _setupNote = "(準備の確かめ: " + problem + ")";
            }
            return null;
        }

        /// <summary>依頼を置いてタスクを起こし、結果を待つ。うまくいけば null、起こせなければ <see cref="RunFailed"/>、それ以外は理由。</summary>
        private static async Task<string?> RunSwitchTaskAsync(Plan plan)
        {
            string req = Path.Combine(SwitchBase, "request");
            string status = Path.Combine(SwitchBase, "status", "result.txt");
            string id = Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(Path.Combine(req, "serial.txt"), Path.GetFileName(plan.RuntimeDir), Encoding.ASCII);
                File.WriteAllBytes(Path.Combine(req, "displayinfo.setpm"), plan.DisplayInfo);
                File.WriteAllBytes(Path.Combine(req, "screenplane.setpm"), plan.ScreenPlane);
                File.WriteAllText(Path.Combine(req, "id.txt"), id, Encoding.ASCII);
            }
            catch (Exception) { return RunFailed; }

            var run = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Run /TN \"{TobiiDisplayConfig.SwitchTaskPath}{TobiiDisplayConfig.SwitchTaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (run == null) return RunFailed;
            await run.WaitForExitAsync();
            if (run.ExitCode != 0) return RunFailed;

            // サービスの停止・起動を含むので数秒〜十数秒かかる。
            var until = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(300);
                string text;
                try { text = File.Exists(status) ? File.ReadAllText(status).Trim() : ""; }
                catch (IOException) { continue; }
                if (!text.StartsWith(id, StringComparison.Ordinal)) continue;
                string rest = text.Substring(id.Length).Trim();
                if (rest == "ok") return null;
                return "Tobii の画面設定を変えられませんでした(元に戻しました)。\n" + rest;
            }
            return "Tobii の画面設定の切り替えが終わりませんでした。Tobii Experience で画面を確かめてください。";
        }

        /// <summary>
        /// 使うアイトラッカーの設定フォルダ(ProgramData\...\製造番号)。最後につないだもの、無ければ一番新しく設定したもの。
        /// </summary>
        private static string? FindTrackerDir(out string? trackerUrl)
        {
            trackerUrl = null;
            if (!Directory.Exists(RuntimeRoot)) return null;
            var dirs = Directory.GetDirectories(RuntimeRoot)
                .SelectMany(Directory.GetDirectories)
                .Where(d => File.Exists(Path.Combine(d, "displayinfo.setpm")) && File.Exists(Path.Combine(d, "screenplane.setpm")))
                .ToList();
            if (dirs.Count == 0) return null;

            string common = Path.Combine(InteractionDir, "engine.commonSettings.txt");
            string? last = File.Exists(common) ? TobiiDisplayConfig.LastConnectedTracker(File.ReadAllText(common)) : null;
            string? serial = TobiiDisplayConfig.SerialFromTrackerUrl(last);
            string? dir = serial == null ? null :
                dirs.FirstOrDefault(d => string.Equals(Path.GetFileName(d), serial, StringComparison.OrdinalIgnoreCase));
            dir ??= dirs.OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, "displayinfo.setpm"))).First();
            trackerUrl = "tobii-prp://" + Path.GetFileName(dir);
            return dir;
        }

        /// <summary>モニタの EDID(レジストリの Device Parameters\EDID)。読めなければ null。</summary>
        private static byte[]? ReadEdid(string instanceId)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(TobiiDisplayConfig.RegistryEnumPath(instanceId) + @"\Device Parameters");
                return key?.GetValue("EDID") as byte[];
            }
            catch (Exception) { return null; }
        }

        /// <summary>「\\.\DISPLAY1」から、そのモニタの ID(DISPLAY\型番\インスタンス)。取れなければ null。</summary>
        private static string? InstanceIdOf(string adapterDeviceName)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            for (uint i = 0; EnumDisplayDevices(adapterDeviceName, i, ref dd, EDD_GET_DEVICE_INTERFACE_NAME); i++)
            {
                if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0)
                {
                    string? id = TobiiDisplayConfig.InstanceIdFromInterfacePath(dd.DeviceID);
                    if (id != null) return id;
                }
                dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            }
            return null;
        }

        // ---- Win32 ----

        private const uint EDD_GET_DEVICE_INTERFACE_NAME = 0x00000001;
        private const int DISPLAY_DEVICE_ACTIVE = 0x00000001;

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

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplayDevices(string? device, uint devNum, ref DISPLAY_DEVICE displayDevice, uint flags);
    }
}
