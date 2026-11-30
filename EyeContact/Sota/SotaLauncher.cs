using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace EyeContact
{
    /// <summary>
    /// Sota 側の SotaServer を、このアプリから SSH で起動する(コマンドプロンプトを使わずに済むように)。
    ///
    /// 1. Sota に SSH でつなぐ(既定 root / edison00。Sota の出荷時の設定)
    /// 2. アプリに入っている SotaServer.jar と Sota の /home/vstone/SotaServer.jar を比べ(md5)、無い・違うなら送る
    /// 3. すでに動いていて jar も同じなら何もしない。jar を入れ替えたなら、動いている古いものを止める
    /// 4. 裏で起動し(SSH を切っても動き続ける)、ポートが開くまで待つ。出力は Sota の /tmp/sotaserver.log
    ///
    /// /home/vstone に置くのは、jar の Class-Path(lib/sotalib.jar など)が /home/vstone/lib を指すようにするため。
    /// SSH のホスト鍵は確かめない(研究室の中の Sota につなぐだけのため)。
    /// </summary>
    public static class SotaLauncher
    {
        public const string DefaultUser = "root";
        public const string DefaultPassword = "edison00";

        private const string RemoteDir = "/home/vstone";
        private const string RemoteJar = RemoteDir + "/SotaServer.jar";
        private const string JavaPath = "/home/vstone/java/jdk1.8.0_40/bin/java";
        private const string LogPath = "/tmp/sotaserver.log";
        private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(25);

        /// <summary>アプリといっしょに置かれる SotaServer.jar。</summary>
        public static string BundledJarPath => Path.Combine(AppContext.BaseDirectory, "sotaBridge", "SotaServer.jar");

        /// <summary>SotaServer を動いている状態にする。うまくいけば null、だめなら理由。</summary>
        public static Task<string?> EnsureServerAsync(string host, int port, string user, string password,
                                                      Action<string> progress, CancellationToken ct = default)
            => Task.Run(() => EnsureServer(host, port, user, password, progress, ct), ct);

        /// <summary>Sota 側の SotaServer を止める。うまくいけば null、だめなら理由。</summary>
        public static Task<string?> StopServerAsync(string host, int port, string user, string password)
            => Task.Run(() =>
            {
                using var ssh = Open(host, user, password, out string? err);
                if (ssh == null) return err;
                Kill(ssh, port);
                return IsListening(ssh, port) ? "止められませんでした" : null;
            });

        private static string? EnsureServer(string host, int port, string user, string password, Action<string> progress, CancellationToken ct)
        {
            progress("Sota に SSH でつないでいます…");
            using var ssh = Open(host, user, password, out string? err);
            if (ssh == null) return err;

            bool updated = false;
            if (File.Exists(BundledJarPath))
            {
                byte[] jar = File.ReadAllBytes(BundledJarPath);
                string local = Convert.ToHexString(MD5.HashData(jar)).ToLowerInvariant();
                string remote = Run(ssh, $"md5sum {RemoteJar} 2>/dev/null | cut -d' ' -f1").Trim();
                if (remote != local)
                {
                    progress(remote.Length == 0 ? "SotaServer を Sota に送っています…" : "Sota の SotaServer を新しいものに入れ替えています…");
                    string? up = Upload(ssh, jar, local);
                    if (up != null) return up;
                    updated = true;
                }
            }
            else if (Run(ssh, $"test -f {RemoteJar} && echo yes").Trim() != "yes")
            {
                return $"SotaServer.jar がアプリにも Sota にもありません({BundledJarPath})";
            }
            ct.ThrowIfCancellationRequested();

            if (IsListening(ssh, port))
            {
                if (!updated) return null;   // もう動いている
                progress("古い SotaServer を止めています…");
                Kill(ssh, port);
                for (int i = 0; i < 20 && IsListening(ssh, port); i++) Thread.Sleep(250);
            }

            progress("SotaServer を起動しています…");
            // 括弧の中で & すると、SSH を切っても止まらない(nohup が無い Sota でも動くよう、あるときだけ使う)
            Run(ssh, $"cd {RemoteDir} && rm -f {LogPath}; N=$(command -v nohup); " +
                     $"($N {JavaPath} -Djava.library.path={RemoteDir}/lib -jar SotaServer.jar > {LogPath} 2>&1 < /dev/null &); echo started");

            var until = DateTime.UtcNow + StartWait;
            while (DateTime.UtcNow < until)
            {
                ct.ThrowIfCancellationRequested();
                if (IsListening(ssh, port)) return null;
                Thread.Sleep(500);
            }
            string log = Run(ssh, $"tail -n 15 {LogPath} 2>/dev/null").Trim();
            return "SotaServer が起動しませんでした。" + (log.Length > 0 ? "Sota 側の出力:\n" + log : "Sota 側の出力もありません");
        }

        private static SshClient? Open(string host, string user, string password, out string? error)
        {
            error = null;
            var ssh = new SshClient(host, 22, user, password);
            ssh.ConnectionInfo.Timeout = TimeSpan.FromSeconds(8);
            try
            {
                ssh.Connect();
                return ssh;
            }
            catch (SshAuthenticationException)
            {
                error = "Sota のパスワードが違います(出荷時は edison00)";
            }
            catch (Exception ex)
            {
                error = $"Sota に SSH でつなげませんでした({ex.Message})。Sota の電源が入っているか、IP アドレスと、PC と同じネットワークかを確かめてください";
            }
            ssh.Dispose();
            return null;
        }

        /// <summary>
        /// jar を送る。SCP は使わず(SSH.NET で非推奨)、cat に標準入力で流し込み、送り終えたら名前を変える
        /// (途中で切れても、壊れた jar で上書きしないため)。送ったあと md5 で確かめる。
        /// </summary>
        private static string? Upload(SshClient ssh, byte[] jar, string expectedMd5)
        {
            try
            {
                using (var cmd = ssh.CreateCommand($"cat > {RemoteJar}.tmp && mv -f {RemoteJar}.tmp {RemoteJar}"))
                {
                    cmd.CommandTimeout = TimeSpan.FromSeconds(30);
                    var ar = cmd.BeginExecute();
                    using (var input = cmd.CreateInputStream())
                        input.Write(jar, 0, jar.Length);
                    cmd.EndExecute(ar);
                }
                string md5 = Run(ssh, $"md5sum {RemoteJar} 2>/dev/null | cut -d' ' -f1").Trim();
                return md5 == expectedMd5 ? null : "SotaServer.jar を Sota に送れませんでした(送ったあとの中身が違います)";
            }
            catch (Exception ex)
            {
                return "SotaServer.jar を Sota に送れませんでした: " + ex.Message;
            }
        }

        private static string Run(SshClient ssh, string command)
        {
            using var cmd = ssh.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromSeconds(20);
            return cmd.Execute() ?? "";
        }

        private static bool IsListening(SshClient ssh, int port) =>
            Run(ssh, $"netstat -tln 2>/dev/null | grep -c ':{port} '").Trim() is string s && int.TryParse(s, out int n) && n > 0;

        private static void Kill(SshClient ssh, int port) =>
            Run(ssh, $"for p in $(netstat -tlnp 2>/dev/null | grep ':{port} ' | awk '{{print $7}}' | cut -d/ -f1); do kill $p; done");

        // ---- パスワードの保存(この PC のこのユーザーだけが読める形) ----

        public static string? Protect(string? plain)
        {
            if (string.IsNullOrEmpty(plain)) return null;
            byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }

        public static string? Unprotect(string? stored)
        {
            if (string.IsNullOrEmpty(stored)) return null;
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));
            }
            catch
            {
                return null;
            }
        }
    }
}
