using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace EyeContact
{
    /// <summary>
    /// 子プロセス(g3Bridge等)を、親プロセス(このアプリ)がどんな終了の仕方をしても
    /// (正常終了・クラッシュ・タスクマネージャーでの強制終了・デバッガの「停止」ボタン等)
    /// 道連れに終了させるためのWindows Job Object。
    ///
    /// MainWindow_Closingイベントだけに頼ると、正常終了(ウィンドウを閉じる)以外の経路
    /// (デバッガの強制停止、タスクマネージャーでの強制終了等)ではそもそも呼ばれず、
    /// 子プロセスが孤児として生き残り続けてしまう。孤児が生き残ると、g3_bridge.pyを
    /// 直しても「古いコードのまま動いている孤児プロセス」に繋がり続ける限り変更が反映されず、
    /// 「未知のコマンド」のような紛らわしい不具合の再発原因になる(較正・ライブ監視の
    /// コマンド追加時に実際に発生した)。OSレベルのJob Objectを使えば、
    /// 終了経路によらず確実に子プロセスを道連れにできる。
    /// </summary>
    public static class ChildProcessTracker
    {
        private static readonly IntPtr _jobHandle;

        static ChildProcessTracker()
        {
            _jobHandle = CreateJobObject(IntPtr.Zero, null);

            var info = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            };
            var extendedInfo = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = info
            };

            int length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr extendedInfoPtr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(extendedInfo, extendedInfoPtr, false);
                if (!SetInformationJobObject(_jobHandle, JobObjectInfoType.ExtendedLimitInformation, extendedInfoPtr, (uint)length))
                {
                    throw new Win32Exception();
                }
            }
            finally
            {
                Marshal.FreeHGlobal(extendedInfoPtr);
            }
        }

        /// <summary>起動済みのプロセスをJob Objectに登録する。このアプリが終了すればOSが自動的に
        /// 子プロセスも終了させるようになる。失敗しても(古いWindows等)致命的ではないので
        /// 例外は握りつぶし、従来通りMainWindow_Closingでのベストエフォットな終了に委ねる。</summary>
        public static void AddProcess(Process process)
        {
            try
            {
                AssignProcessToJobObject(_jobHandle, process.Handle);
            }
            catch
            {
                // Job Object登録に失敗しても致命的ではない(MainWindow_Closingでの終了処理は別途生きている)。
            }
        }

        #region P/Invoke
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr hJob, JobObjectInfoType infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        private enum JobObjectInfoType
        {
            ExtendedLimitInformation = 9
        }

        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
        #endregion
    }
}
