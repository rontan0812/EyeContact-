using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using GazeTrainingCore;

namespace EyeContact
{
    /// <summary>Eye Tracker 5 の視線の受信の状態。</summary>
    public enum Et5GazeState
    {
        /// <summary>受信していない(使っている画面が無い)。</summary>
        Stopped,
        /// <summary>つなぎに行っている途中。</summary>
        Starting,
        /// <summary>tobii_stream_engine.dll が読めない(アプリと同じフォルダに無い等)。</summary>
        NoDll,
        /// <summary>Eye Tracker 5 が見つからない(USB・Tobii Experience)。1 秒ごとに探し直す。</summary>
        NoDevice,
        /// <summary>つながっていて、視線の点を受け取れる。</summary>
        Connected,
        /// <summary>途中で切れたので、つなぎ直している。</summary>
        Reconnecting,
        /// <summary>そのほかの失敗(<see cref="Et5GazeStream.LastError"/> に理由)。</summary>
        Error,
    }

    /// <summary>
    /// Eye Tracker 5 の視線の点を、トレーニング課題の操作のために受け取る(アプリ内で 1 つだけ)。
    ///
    /// 録画で使っている eyeTrack.exe は視線をファイルに書くだけで、こちらへは送ってこない。
    /// そこで、同じフォルダにある tobii_stream_engine.dll(4.1、eyeTrack.exe が使っているのと同じ物)を
    /// 直接呼んで、視線の点(画面に対する 0〜1 の位置)を受け取る。eyeTrack.exe が動いていても
    /// 同時に受け取れる(Tobii のサービスが複数のアプリに配る)。
    ///
    /// 使い方: 視線で操作する画面が開いている間だけ <see cref="Acquire"/> し、閉じるときに
    /// <see cref="Release"/> する。最後の 1 つが Release すると受信を止めて機器を手放す。
    ///
    /// 受け取った点は課題の操作に使うだけで、保存も送信もしない(機器を開くときに
    /// 「対話用(interactive)」と申告している。eyeTrack.exe と同じ申告)。
    ///
    /// Stream Engine の呼び方(引数の数・構造体の並び)は、同梱の eyeTrack.exe が実際に呼んでいる形に
    /// そろえてある(逆アセンブルで確認: tobii_device_create は 4 引数で field_of_use = 1、
    /// tobii_wait_for_callbacks は 2 引数、tobii_gaze_point_t は timestamp_us(8)・validity(4)・x(4)・y(4))。
    /// </summary>
    public sealed class Et5GazeStream
    {
        public static Et5GazeStream Shared { get; } = new();

        private readonly object _lock = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Thread? _thread;
        private volatile bool _stop;
        private int _refCount;
        // つなぎ直しのたびに増やす。古い受信スレッドは自分の番号と違えば抜ける(2 本同時に動かさない)。
        private volatile int _generation;

        // 直近 1 秒の有効な点の数を数えて、受信の速さ(点/秒)を出す。
        private readonly System.Collections.Generic.Queue<double> _recentValid = new();

        /// <summary>ならした視線の点(0〜1、Eye Tracker 5 のモニタ全体に対する位置)。</summary>
        public GazeSmoother Smoother { get; } = GazePipeline.CreateSmoother();

        public Et5GazeState State { get; private set; } = Et5GazeState.Stopped;

        /// <summary>直近の失敗の理由(表示用)。</summary>
        public string? LastError { get; private set; }

        /// <summary>この受信用の時計(秒)。<see cref="Smoother"/> に入れる時刻と同じ物。</summary>
        public double NowSec => _clock.Elapsed.TotalSeconds;

        /// <summary>直近 1 秒に受け取った有効な点の数(≒ 点/秒)。</summary>
        public int ValidPointsPerSecond
        {
            get
            {
                lock (_recentValid)
                {
                    TrimRecent(NowSec);
                    return _recentValid.Count;
                }
            }
        }

        // ---- 較正用: ならす前の点をそのまま貯める ----
        private System.Collections.Generic.List<(double T, double X, double Y)>? _capture;

        /// <summary>ならす前の有効な点を貯め始める(較正で使う。時刻は <see cref="NowSec"/>)。</summary>
        public void StartCapture() { lock (_lock) _capture = new(); }

        /// <summary>貯めている途中の点の写し(貯めるのは続ける)。較正で、印を見たかを表示中に確かめるのに使う。</summary>
        public System.Collections.Generic.List<(double T, double X, double Y)> PeekCapture()
        {
            lock (_lock) return _capture != null ? new(_capture) : new();
        }

        /// <summary>貯めた点を返して、貯めるのをやめる。</summary>
        public System.Collections.Generic.List<(double T, double X, double Y)> StopCapture()
        {
            lock (_lock)
            {
                var c = _capture ?? new();
                _capture = null;
                return c;
            }
        }

        private void AddCapture(double t, double x, double y)
        {
            lock (_lock) _capture?.Add((t, x, y));
        }

        /// <summary>今のならした視線の点。瞬きなどの短い途切れは直前の点を保つ。届いていなければ null。</summary>
        public (double X, double Y)? Current => Smoother.Get(NowSec);

        // ---- 評価(自動撮影)用の模擬視線。人が使うときは使わない ----
        private Func<(double X, double Y)?>? _simProvider;

        /// <summary>
        /// 機器の代わりに、渡した関数から視線の点(Eye Tracker 5 のモニタ全体に対する 0〜1、null = 見失い)を
        /// 毎秒 60 回受け取る。自動撮影で、視線で課題を操作したときの画面を作るため。null で解除。
        /// </summary>
        internal void SimulateForEval(Func<(double X, double Y)?>? provider)
        {
            lock (_lock)
            {
                _simProvider = provider;
                // すでに受信中なら、模擬の受信スレッドをここで始める(本物のスレッドは SimActive を見て抜ける)。
                if (provider != null && _refCount > 0)
                {
                    _stop = false;
                    Smoother.Reset();
                    _thread = new Thread(RunSimulated) { IsBackground = true, Name = "Et5GazeStream(sim)" };
                    _thread.Start();
                }
            }
        }

        // 模擬の視線を使っている間は、本物の受信スレッド(前の課題で止めきれずに残っているもの)は何もしない。
        private bool SimActive { get { lock (_lock) return _simProvider != null; } }

        private void RunSimulated()
        {
            State = Et5GazeState.Connected;
            LastError = null;
            while (!_stop)
            {
                Func<(double X, double Y)?>? p;
                lock (_lock) p = _simProvider;
                if (p == null) break;
                var g = p();
                if (g != null)
                {
                    double now = NowSec;
                    Smoother.Add(now, g.Value.X, g.Value.Y);
                    AddCapture(now, g.Value.X, g.Value.Y);
                    lock (_recentValid) { _recentValid.Enqueue(now); TrimRecent(now); }
                }
                Thread.Sleep(16);
            }
        }

        /// <summary>受信を使い始める(最初の 1 つで受信を始める)。</summary>
        public void Acquire()
        {
            lock (_lock)
            {
                _refCount++;
                if (_refCount > 1 && _thread != null) return;
                _stop = false;
                Smoother.Reset();
                State = Et5GazeState.Starting;
                LastError = null;
                _thread = new Thread(_simProvider != null ? RunSimulated : Run) { IsBackground = true, Name = "Et5GazeStream" };
                _thread.Start();
            }
        }

        /// <summary>使い終わる(最後の 1 つで受信を止め、機器を手放す)。</summary>
        public void Release()
        {
            Thread? t = null;
            lock (_lock)
            {
                if (_refCount == 0) return;
                _refCount--;
                if (_refCount > 0) return;
                _stop = true;
                t = _thread;
                _thread = null;
            }
            // 受信スレッドは最大 1 秒ほど待ちに入っているので、少し待ってから手放す。
            // 待ち切れなくてもスレッドは自分で後片付けして終わる(背景スレッド)。
            t?.Join(1500);
            State = Et5GazeState.Stopped;
        }

        private bool Stopped(int gen) => _stop || SimActive || gen != _generation;

        /// <summary>
        /// 受信中なら、機器とのつながりを作り直す。Tobii の画面設定を変えたあとに呼ぶ
        /// (Stream Engine はつながりを作るときに画面の情報を読むので、作り直さないと前の画面のままになる)。
        /// 古いスレッドの終わりを少し待つ(待ち切れなくても、番号が変わっているので古いスレッドは自分で抜ける)。
        /// </summary>
        public void Reconnect()
        {
            Thread? old, next;
            lock (_lock)
            {
                if (_refCount == 0 || _simProvider != null) return;
                _generation++;
                old = _thread;
                Smoother.Reset();
                State = Et5GazeState.Starting;
                LastError = null;
                next = new Thread(Run) { IsBackground = true, Name = "Et5GazeStream" };
                _thread = next;
            }
            old?.Join(3000);
            lock (_lock)
            {
                // 待っている間に止められた・もう一度つなぎ直されたなら始めない。
                if (_refCount > 0 && !_stop && _thread == next) next.Start();
            }
        }

        // ---------------- 受信スレッド ----------------

        private void Run()
        {
            int gen = _generation;
            IntPtr api = IntPtr.Zero;
            try
            {
                int r;
                try
                {
                    r = Native.tobii_api_create(out api, IntPtr.Zero, IntPtr.Zero);
                }
                catch (DllNotFoundException ex)
                {
                    Fail(Et5GazeState.NoDll, "tobii_stream_engine.dll が見つかりません(アプリと同じフォルダに必要): " + ex.Message);
                    return;
                }
                catch (BadImageFormatException ex)
                {
                    Fail(Et5GazeState.NoDll, "tobii_stream_engine.dll を読み込めません(32/64 ビットの違い): " + ex.Message);
                    return;
                }
                catch (EntryPointNotFoundException ex)
                {
                    Fail(Et5GazeState.NoDll, "tobii_stream_engine.dll の版が合いません: " + ex.Message);
                    return;
                }
                if (r != Native.NO_ERROR || api == IntPtr.Zero)
                {
                    Fail(Et5GazeState.Error, "Stream Engine を開けません: " + Describe(r));
                    return;
                }

                while (!Stopped(gen))
                {
                    string? url = FindFirstDevice(api);
                    if (url == null)
                    {
                        Fail(Et5GazeState.NoDevice, "Eye Tracker 5 が見つかりません");
                        SleepUnlessStopped(1000);
                        continue;
                    }

                    r = Native.tobii_device_create(api, url, Native.FIELD_OF_USE_INTERACTIVE, out IntPtr device);
                    if (r != Native.NO_ERROR || device == IntPtr.Zero)
                    {
                        Fail(Et5GazeState.NoDevice, "Eye Tracker 5 を開けません: " + Describe(r));
                        SleepUnlessStopped(1000);
                        continue;
                    }

                    try
                    {
                        RunDevice(device, gen);
                    }
                    finally
                    {
                        try { Native.tobii_gaze_point_unsubscribe(device); } catch { /* 後片付けの失敗は無視 */ }
                        try { Native.tobii_device_destroy(device); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                // 想定外の失敗でもアプリは落とさない(課題はマウスで続けられる)。
                Fail(Et5GazeState.Error, ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (api != IntPtr.Zero)
                {
                    try { Native.tobii_api_destroy(api); } catch { }
                }
                if (_stop) State = Et5GazeState.Stopped;
            }
        }

        private void RunDevice(IntPtr device, int gen)
        {
            int r = Native.tobii_gaze_point_subscribe(device, _gazeCallback, IntPtr.Zero);
            if (r != Native.NO_ERROR)
            {
                Fail(Et5GazeState.Error, "視線の点を受け取れません: " + Describe(r));
                SleepUnlessStopped(1000);
                return;
            }

            State = Et5GazeState.Connected;
            LastError = null;
            var devices = new[] { device };
            while (!Stopped(gen))
            {
                r = Native.tobii_wait_for_callbacks(1, devices);
                if (r == Native.NO_ERROR || r == Native.TIMED_OUT)
                    r = Native.tobii_device_process_callbacks(device);

                if (r == Native.NO_ERROR || r == Native.TIMED_OUT) continue;

                if (r == Native.CONNECTION_FAILED || r == Native.CONNECTION_FAILED_DRIVER)
                {
                    // ケーブルが抜けた・PC がスリープから戻った等。つなぎ直す。
                    State = Et5GazeState.Reconnecting;
                    Smoother.Reset();
                    while (!Stopped(gen))
                    {
                        if (Native.tobii_device_reconnect(device) == Native.NO_ERROR)
                        {
                            State = Et5GazeState.Connected;
                            break;
                        }
                        SleepUnlessStopped(500);
                    }
                    continue;
                }

                Fail(Et5GazeState.Error, "受信中の失敗: " + Describe(r));
                SleepUnlessStopped(200);
            }
        }

        // Stream Engine から呼ばれる(tobii_device_process_callbacks の中、受信スレッド上)。
        // デリゲートは GC に回収されないよう、フィールドで持ち続ける。
        private readonly Native.GazePointCallback _gazeCallback;

        private Et5GazeStream()
        {
            _gazeCallback = OnGazePoint;
        }

        private void OnGazePoint(IntPtr gazePoint, IntPtr userData)
        {
            if (gazePoint == IntPtr.Zero) return;
            var gp = Marshal.PtrToStructure<Native.GazePoint>(gazePoint);
            if (gp.Validity != Native.VALIDITY_VALID) return;

            double now = NowSec;
            Smoother.Add(now, gp.X, gp.Y);
            AddCapture(now, gp.X, gp.Y);
            lock (_recentValid)
            {
                _recentValid.Enqueue(now);
                TrimRecent(now);
            }
        }

        private void TrimRecent(double now)
        {
            while (_recentValid.Count > 0 && _recentValid.Peek() < now - 1.0) _recentValid.Dequeue();
        }

        private static string? FindFirstDevice(IntPtr api)
        {
            string? found = null;
            Native.UrlReceiver receiver = (url, _) =>
            {
                if (found == null && url != IntPtr.Zero) found = Marshal.PtrToStringUTF8(url);
            };
            int r = Native.tobii_enumerate_local_device_urls(api, receiver, IntPtr.Zero);
            GC.KeepAlive(receiver);
            return r == Native.NO_ERROR ? found : null;
        }

        private void Fail(Et5GazeState state, string message)
        {
            if (SimActive) return;
            State = state;
            LastError = message;
            Debug.WriteLine("[Et5GazeStream] " + message);
        }

        private void SleepUnlessStopped(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (!_stop && sw.ElapsedMilliseconds < ms) Thread.Sleep(50);
        }

        private static string Describe(int error)
        {
            try
            {
                IntPtr p = Native.tobii_error_message(error);
                string? s = p == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(p);
                return string.IsNullOrEmpty(s) ? $"エラー {error}" : $"{s} ({error})";
            }
            catch
            {
                return $"エラー {error}";
            }
        }

        /// <summary>tobii_stream_engine.dll(Stream Engine 4.1)の呼び出し。</summary>
        private static class Native
        {
            private const string Dll = "tobii_stream_engine";

            public const int NO_ERROR = 0;
            public const int CONNECTION_FAILED = 5;
            public const int TIMED_OUT = 6;
            public const int CONNECTION_FAILED_DRIVER = 18;

            /// <summary>tobii_field_of_use_t の「対話用」(視線を保存・送信しない使い方)。</summary>
            public const int FIELD_OF_USE_INTERACTIVE = 1;

            public const int VALIDITY_VALID = 1;

            [StructLayout(LayoutKind.Sequential)]
            public struct GazePoint
            {
                public long TimestampUs;
                public int Validity;
                public float X;
                public float Y;
            }

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            public delegate void UrlReceiver(IntPtr url, IntPtr userData);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            public delegate void GazePointCallback(IntPtr gazePoint, IntPtr userData);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_api_create(out IntPtr api, IntPtr customAlloc, IntPtr customLog);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_api_destroy(IntPtr api);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_enumerate_local_device_urls(IntPtr api, UrlReceiver receiver, IntPtr userData);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_device_create(IntPtr api,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string url, int fieldOfUse, out IntPtr device);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_device_destroy(IntPtr device);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_device_reconnect(IntPtr device);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_wait_for_callbacks(int deviceCount, [In] IntPtr[] devices);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_device_process_callbacks(IntPtr device);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_gaze_point_subscribe(IntPtr device, GazePointCallback callback, IntPtr userData);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int tobii_gaze_point_unsubscribe(IntPtr device);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr tobii_error_message(int error);
        }
    }
}
