using System.Collections;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Pic2Video;

/// <summary>整數輸入欄：可輸入、按上下鈕、方向鍵或滾輪調整。</summary>
public class NumericBox : Control
{
    static DependencyProperty Register<T>(string name, T defaultValue, PropertyChangedCallback? changed = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(NumericBox), new FrameworkPropertyMetadata(defaultValue,
            changed == null ? FrameworkPropertyMetadataOptions.None : FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, changed));

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), 0, (d, _) => ((NumericBox)d).OnValueChanged());
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), 0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), 100);
    public static readonly DependencyProperty SuffixProperty = Register(nameof(Suffix), "");

    public int Value { get => (int)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public int Minimum { get => (int)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public int Maximum { get => (int)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public string Suffix { get => (string)GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }

    public event EventHandler? ValueChanged;
    TextBox? text;

    void OnValueChanged()
    {
        ShowValue();
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    public override void OnApplyTemplate()
    {
        text = (TextBox)GetTemplateChild("PART_Text");
        text.LostKeyboardFocus += (_, _) => Commit();
        ((RepeatButton)GetTemplateChild("PART_Up")).Click += (_, _) => Step(1);
        ((RepeatButton)GetTemplateChild("PART_Down")).Click += (_, _) => Step(-1);
        ShowValue();
    }

    void ShowValue() { if (text != null) text.Text = Value.ToString(); }

    void Commit()
    {
        if (int.TryParse(text!.Text, out var v)) SetCurrentValue(ValueProperty, Math.Clamp(v, Minimum, Maximum));
        ShowValue();
    }

    void Step(int delta)
    {
        Commit();
        SetCurrentValue(ValueProperty, Math.Clamp(Value + delta, Minimum, Maximum));
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Up) Step(1);
        else if (e.Key == Key.Down) Step(-1);
        else if (e.Key == Key.Enter) Commit();
        else return;
        e.Handled = true;
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        if (!IsKeyboardFocusWithin) return; // 未聚焦時讓清單正常捲動
        Step(Math.Sign(e.Delta));
        e.Handled = true;
    }
}

/// <summary>清單拖曳排序（支援多選）。</summary>
public class ListReorder
{
    readonly ListBox list;
    Point start;
    bool armed;
    object? collapseTo;
    InsertLine? line;

    public ListReorder(ListBox list)
    {
        this.list = list;
        list.PreviewMouseLeftButtonDown += OnDown;
        list.PreviewMouseMove += OnMove;
        list.PreviewMouseLeftButtonUp += OnUp;
        list.DragOver += OnDragOver;
        list.DragLeave += (_, _) => ShowLine(null);
        list.Drop += OnDrop;
    }

    /// <summary>滑鼠所在的清單項目；若點在按鈕、輸入欄等元件上則為 null。</summary>
    public static object? ItemAt(ListBox list, object source)
    {
        for (var d = source as DependencyObject; d != null && d != list; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is ButtonBase or TextBoxBase or ComboBox or NumericBox or ScrollBar) return null;
            if (d is ListBoxItem item) return item.DataContext;
        }
        return null;
    }

    void OnDown(object sender, MouseButtonEventArgs e)
    {
        collapseTo = null;
        var item = ItemAt(list, e.OriginalSource);
        armed = item != null;
        start = e.GetPosition(list);
        // 在多選範圍內按下時先保留選取，放開滑鼠才改為單選
        if (armed && list.SelectedItems.Count > 1 && list.SelectedItems.Contains(item) && Keyboard.Modifiers == ModifierKeys.None)
        {
            collapseTo = item;
            e.Handled = true;
        }
    }

    void OnUp(object sender, MouseButtonEventArgs e)
    {
        armed = false;
        if (collapseTo != null) list.SelectedItem = collapseTo;
        collapseTo = null;
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        if (!armed || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(list) - start;
        if (Math.Abs(delta.X) < 5 && Math.Abs(delta.Y) < 5) return;
        armed = false;
        collapseTo = null;
        if (list.SelectedItems.Count > 0) DragDrop.DoDragDrop(list, new DataObject(typeof(ListReorder), this), DragDropEffects.Move);
        ShowLine(null);
    }

    bool IsMine(DragEventArgs e) => e.Data.GetData(typeof(ListReorder)) == this;

    (int Index, double Y) Target(DragEventArgs e)
    {
        var y = 0.0;
        for (var i = 0; i < list.Items.Count; i++)
        {
            var box = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(i);
            var top = box.TranslatePoint(default, list).Y;
            if (e.GetPosition(list).Y < top + box.ActualHeight / 2) return (i, top);
            y = top + box.ActualHeight;
        }
        return (list.Items.Count, y);
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = IsMine(e) ? DragDropEffects.Move : DragDropEffects.None;
        if (!IsMine(e)) return;
        var scroll = (ScrollViewer)list.Template.FindName("Scroll", list);
        var y = e.GetPosition(list).Y;
        if (y < 30) scroll.ScrollToVerticalOffset(scroll.VerticalOffset - 12);
        else if (y > list.ActualHeight - 30) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + 12);
        ShowLine(Target(e).Y);
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        ShowLine(null);
        if (IsMine(e)) MoveSelected(list, Target(e).Index);
    }

    public static void MoveSelected(ListBox list, int index)
    {
        var items = (IList)list.ItemsSource;
        var moving = items.Cast<object>().Where(list.SelectedItems.Contains).ToList();
        index -= moving.Count(m => items.IndexOf(m) < index);
        foreach (var m in moving) items.Remove(m);
        foreach (var m in moving) items.Insert(index++, m);
        foreach (var m in moving) list.SelectedItems.Add(m);
    }

    void ShowLine(double? y)
    {
        var layer = AdornerLayer.GetAdornerLayer(list);
        if (line != null) layer?.Remove(line);
        line = y == null ? null : new InsertLine(list, Math.Clamp(y.Value, 2, list.ActualHeight - 2));
        if (line != null) layer?.Add(line);
    }

    class InsertLine : Adorner
    {
        readonly double y;

        public InsertLine(UIElement element, double y) : base(element)
        {
            this.y = y;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext dc) =>
            dc.DrawRoundedRectangle((Brush)Application.Current.Resources["PinkDeep"], null, new Rect(8, y - 2, AdornedElement.RenderSize.Width - 16, 4), 2, 2);
    }
}

static partial class Native
{
    public struct Rect { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FindWindowW(string? className, string title);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowRect(nint hwnd, out Rect rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    /// <summary>標題列套用馬卡龍粉紅（Windows 11；舊版系統會忽略）。</summary>
    public static void TintTitleBar(Window window) => window.SourceInitialized += (_, _) =>
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        int caption = 0xD6C9FB, text = 0x563D4E; // BGR
        _ = DwmSetWindowAttribute(hwnd, 35, ref caption, 4);
        _ = DwmSetWindowAttribute(hwnd, 36, ref text, 4);
    };
}
