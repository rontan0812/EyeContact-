using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EyeContact
{
    /// <summary>Sota に送った 1 回分の記録。開始時刻は接続してからの経過秒と、PC の時計の両方で持つ。</summary>
    public sealed record SotaEvent(DateTime StartLocal, double StartSec, double EndSec, string Command, string Reply)
    {
        public bool Ok => Reply == "OK";
    }

    /// <summary>
    /// Sota 側で動かす sotaBridge/SotaServer.java とつなぐクライアント。
    /// 1 行に 1 コマンドを送り、Sota が終えたら 1 行("OK" か "ERR …")が返ってくる。
    ///
    /// 決まり:
    ///  - 例外を外に投げない。Sota が落ちても、録画・課題の側は止めない(結果の Reply に理由を入れて返す)。
    ///  - 同時に 2 つは送らない(前の動きが終わってから次を送る)。
    ///  - 送った時刻と終わった時刻を残す。あとで視線データと時間を合わせるため。
    /// </summary>
    public sealed class SotaClient : IDisposable
    {
        public const int DefaultPort = 50000;

        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly Stopwatch _clock = new();
        private readonly List<SotaEvent> _events = new();
        private TcpClient? _tcp;
        private NetworkStream? _stream;
        private StreamReader? _reader;
        private StreamWriter? _writer;

        public bool IsConnected => _tcp?.Connected == true && _writer != null;
        public IReadOnlyList<SotaEvent> Events => _events;

        /// <summary>つなぐ。成功なら null、失敗なら理由の文を返す。</summary>
        public async Task<string?> ConnectAsync(string host, int port, TimeSpan timeout)
        {
            Disconnect();
            var tcp = new TcpClient { NoDelay = true };
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                await tcp.ConnectAsync(host, port, cts.Token);
            }
            catch (OperationCanceledException)
            {
                tcp.Dispose();
                return $"{timeout.TotalSeconds:0} 秒待っても応答がありません(IPアドレス・同じネットワークか・Sota 側の起動を確認)";
            }
            catch (Exception ex)
            {
                tcp.Dispose();
                return ex.Message;
            }

            var stream = tcp.GetStream();
            var utf8 = new UTF8Encoding(false); // BOM を付けない(Java 側で先頭に余計な文字が入る)
            _tcp = tcp;
            _stream = stream;
            _reader = new StreamReader(stream, utf8);
            _writer = new StreamWriter(stream, utf8) { AutoFlush = true, NewLine = "\n" };
            _clock.Restart();
            return null;
        }

        public void Disconnect()
        {
            try { _writer?.Dispose(); } catch { }
            try { _reader?.Dispose(); } catch { }
            try { _tcp?.Dispose(); } catch { }
            _writer = null;
            _reader = null;
            _stream = null;
            _tcp = null;
        }

        /// <summary>
        /// 1 つ送って、終わるまで待つ。つながっていない・時間切れ・切断のときも例外にせず、
        /// Reply にその理由を入れた記録を返す(記録にも残す)。
        /// </summary>
        public Task<SotaEvent> SendAsync(string command, TimeSpan timeout)
        {
            command = OneLine(command);
            return ExchangeAsync(command, async ct =>
            {
                await _writer!.WriteLineAsync(command.AsMemory(), ct);
            }, timeout);
        }

        /// <summary>
        /// PC で作った音声(wav)を送り、Sota のスピーカーで鳴らす。鳴り終わったら返事が来る。
        /// 送り方: "PLAYWAV &lt;バイト数&gt; &lt;記録用の文&gt;" の 1 行のあとに、wav のバイト列をそのまま続ける。
        /// label は記録に残す文(例: 話させた文)。
        /// </summary>
        public Task<SotaEvent> SendWavAsync(byte[] wav, string label, TimeSpan timeout)
        {
            if (wav.Length == 0 || wav.Length > MaxWavBytes)
                return Task.FromResult(Record(DateTime.Now, _clock.Elapsed.TotalSeconds, "VOICE " + OneLine(label),
                    $"ERR 音声の大きさが範囲外です({wav.Length} バイト)"));
            string header = $"PLAYWAV {wav.Length} {OneLine(label)}";
            return ExchangeAsync("VOICE " + OneLine(label), async ct =>
            {
                await _writer!.WriteLineAsync(header.AsMemory(), ct);   // AutoFlush なので、ここで行が出てからバイト列が続く
                await _stream!.WriteAsync(wav, ct);
                await _stream.FlushAsync(ct);
            }, timeout);
        }

        /// <summary>wav 1 つの上限。長すぎる文を誤って送って Sota 側のメモリを使い切らないため(44.1kHz モノラルで約 2 分)。</summary>
        public const int MaxWavBytes = 10 * 1024 * 1024;

        private async Task<SotaEvent> ExchangeAsync(string label, Func<CancellationToken, Task> write, TimeSpan timeout)
        {
            await _lock.WaitAsync();
            try
            {
                var startLocal = DateTime.Now;
                double start = _clock.Elapsed.TotalSeconds;
                string reply;

                if (!IsConnected || _writer == null || _reader == null || _stream == null)
                {
                    reply = "ERR 未接続";
                }
                else
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(timeout);
                        await write(cts.Token);
                        string? line = await _reader.ReadLineAsync(cts.Token);
                        if (line == null)
                        {
                            reply = "ERR Sota 側が切断しました";
                            Disconnect();
                        }
                        else reply = line.Trim();
                    }
                    catch (OperationCanceledException)
                    {
                        // 返事が来ないまま次を送ると、返事の対応がずれる。つなぎ直してもらう。
                        reply = $"ERR {timeout.TotalSeconds:0} 秒で終わらなかったので切断しました";
                        Disconnect();
                    }
                    catch (Exception ex)
                    {
                        reply = "ERR " + ex.Message;
                        Disconnect();
                    }
                }

                return Record(startLocal, start, label, reply);
            }
            finally
            {
                _lock.Release();
            }
        }

        private SotaEvent Record(DateTime startLocal, double start, string command, string reply)
        {
            var ev = new SotaEvent(startLocal, start, _clock.Elapsed.TotalSeconds, command, reply);
            _events.Add(ev);
            return ev;
        }

        /// <summary>送った記録を CSV(UTF-8 BOM 付き。Excel で文字化けしない)に保存する。</summary>
        public void SaveEventsCsv(string path)
        {
            var sb = new StringBuilder();
            sb.AppendLine("pc_time,start_sec,end_sec,duration_sec,command,reply");
            foreach (var e in _events)
            {
                sb.Append(e.StartLocal.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(',')
                  .Append(e.StartSec.ToString("F3", CultureInfo.InvariantCulture)).Append(',')
                  .Append(e.EndSec.ToString("F3", CultureInfo.InvariantCulture)).Append(',')
                  .Append((e.EndSec - e.StartSec).ToString("F3", CultureInfo.InvariantCulture)).Append(',')
                  .Append(Csv(e.Command)).Append(',')
                  .Append(Csv(e.Reply)).AppendLine();
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }

        public void ClearEvents() => _events.Clear();

        private static string OneLine(string s) => s.Replace("\r", " ").Replace("\n", " ").Trim();

        private static string Csv(string s) =>
            s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

        public void Dispose()
        {
            Disconnect();
            _lock.Dispose();
        }
    }
}
