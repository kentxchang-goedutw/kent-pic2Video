using System.Windows;
using System.Windows.Controls;

namespace Pic2Video;

public partial class MessageDialog
{
    MessageDialog(Window? owner, string title, string message)
    {
        InitializeComponent();
        Native.TintTitleBar(this);
        Title = title;
        Body.Text = message;
        owner ??= Application.Current.Windows.OfType<Window>().LastOrDefault(w => w.IsActive && w != this);
        Owner = owner;
        Topmost = owner?.Topmost ?? false;
        WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
    }

    public static void Show(Window? owner, string title, string message, params (string Text, Action Run)[] extra)
    {
        var dialog = new MessageDialog(owner, title, message);
        foreach (var (text, run) in extra)
        {
            var button = new Button { Content = text, Margin = new Thickness(0, 0, 10, 0) };
            button.Click += (_, _) => run();
            dialog.Extra.Children.Add(button);
        }
        dialog.ShowDialog();
    }

    /// <summary>true = 存檔，false = 不存檔，null = 取消。</summary>
    public static bool? AskSave(Window owner, string message)
    {
        bool? answer = null;
        var dialog = new MessageDialog(owner, "尚未存檔", message);
        dialog.OkButton.Content = "取消";
        foreach (var (text, value, color) in new[] { ("存檔", true, "Mint"), ("不存檔", false, "Peach") })
        {
            var button = new Button { Content = text, MinWidth = 90, Margin = new Thickness(0, 0, 10, 0) };
            button.SetResourceReference(BackgroundProperty, color);
            button.Click += (_, _) =>
            {
                answer = value;
                dialog.Close();
            };
            dialog.Extra.Children.Add(button);
        }
        dialog.ShowDialog();
        return answer;
    }

    void OnOk(object sender, RoutedEventArgs e) => Close();
}
