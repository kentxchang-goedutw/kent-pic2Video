using System.ComponentModel;
using System.Windows;

namespace Pic2Video;

/// <summary>顯示匯出進度，匯出工作結束後自動關閉；按取消或關閉視窗會中止 ffmpeg。</summary>
public partial class ProgressWindow
{
    readonly CancellationTokenSource cancel = new();
    Task? work;

    ProgressWindow(Window owner)
    {
        InitializeComponent();
        Native.TintTitleBar(this);
        Owner = owner;
    }

    public static Task Run(Window owner, Func<IProgress<(double, string)>, CancellationToken, Task> start)
    {
        var window = new ProgressWindow(owner);
        window.Loaded += async (_, _) =>
        {
            var progress = new Progress<(double Percent, string Text)>(window.Update);
            window.work = Task.Run(() => start(progress, window.cancel.Token));
            await Task.WhenAny(window.work);
            window.Close();
        };
        window.ShowDialog();
        return window.work!;
    }

    void Update((double Percent, string Text) p)
    {
        if (cancel.IsCancellationRequested) return;
        Bar.Value = p.Percent;
        Percent.Text = $"{p.Percent:0}%";
        Status.Text = p.Text;
    }

    void OnCancel(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (work?.IsCompleted != true)
        {
            e.Cancel = true;
            cancel.Cancel();
            CancelButton.IsEnabled = false;
            Status.Text = "正在取消…";
        }
        base.OnClosing(e);
    }
}
