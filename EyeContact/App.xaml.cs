using System;
using System.Windows;
using System.Windows.Threading;

namespace EyeContact
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // 思いがけないエラーでアプリが落ちないようにする(計測中のデータを失わないため)。理由は画面に出す。
            DispatcherUnhandledException += OnUnhandled;
        }

        private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            MessageBox.Show($"思いがけないエラーが起きました。操作をやり直してください。\n\n{e.Exception.Message}",
                "EyeContact", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            EyeTrackRecorder.Shared.Shutdown();
            SotaService.Shared.Shutdown();
            base.OnExit(e);
        }
    }
}
