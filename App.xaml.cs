using System.Windows;

namespace Pic2Video;

public partial class App : Application
{
    public const string Title = "多功能圖片影音製作器-影像、音樂與轉場自由搭配V7.1 (Made by 阿剛老師)";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            MessageDialog.Show(null, "程式錯誤", args.Exception.Message);
        };

        if (!Payload.NeedsExtract())
        {
            OpenMain();
            return;
        }
        var splash = new SplashWindow();
        splash.Show();
        try
        {
            await Task.Run(Payload.Extract);
        }
        catch (Exception ex)
        {
            MessageDialog.Show(splash, "錯誤", $"無法準備內建的 ffmpeg 與字型檔。\n\n位置：{Payload.Dir}\n\n{ex.Message}");
            Shutdown(1);
            return;
        }
        OpenMain();
        splash.Close();
    }

    void OpenMain()
    {
        MainWindow = new MainWindow();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow.Show();
    }
}
