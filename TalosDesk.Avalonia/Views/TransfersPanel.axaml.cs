using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Ssh;
using TalosDesk.Theming;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>
/// 左边竖条「传输」那一格的内容:全局传输流水。
/// 对齐 WPF 壳 Views/TransfersPanel.xaml.cs。
/// </summary>
public partial class TransfersPanel : UserControl
{
    public TransfersPanel()
    {
        InitializeComponent();

        TransferJournal.Records.CollectionChanged += OnRecordsChanged;
        Rebuild();

        DetachedFromVisualTree += (_, _) => TransferJournal.Records.CollectionChanged -= OnRecordsChanged;
    }

    private void OnRecordsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 保险:重建要碰控件,只能在 UI 线程上做。
        // TransferJournal 自己会调度回 UI 线程,但这一栏订阅的是全局集合,
        // 万一还有别的路径从后台线程改了它,这里再挡一道。
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Rebuild);
            return;
        }

        Rebuild();
    }

    /// <summary>换主题后按快照色重画。</summary>
    public void Refresh() => Rebuild();

    /// <summary>整份流水重新画一遍。</summary>
    private void Rebuild()
    {
        List.Children.Clear();

        var records = TransferJournal.Records;
        Empty.IsVisible = records.Count == 0;

        foreach (var record in records)
            List.Children.Add(BuildRow(record));
    }

    private Border BuildRow(TransferRecord record)
    {
        var strokeKey = record.State == "失败" ? "DangerBrush"
            : record.State == "完成" ? "OkBrush"
            : "TextFaintBrush";

        var icon = new Path
        {
            Width = 13,
            Height = 13,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Stretch = Stretch.Uniform,
            // Path 的 Fill 默认是黑色,封闭几何不置空会变成黑块。
            Fill = Brushes.Transparent,
            Data = ThemeLookup.IconGeometry(record.IsUpload ? "IconUp" : "IconTransfer"),
            Stroke = ThemeLookup.Brush(strokeKey),
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };

        var title = ViewText.Plain(record.Title, 11.5);

        var summary = ViewText.Plain(record.Summary, 10.5,
            record.State == "失败" ? "DangerBrush" : "TextFaintBrush");
        summary.Margin = new Thickness(0, 2, 0, 0);

        var time = ViewText.Plain(record.StartedAt.ToString("HH:mm:ss"), 10, "TextFaintBrush", wrap: false);
        time.HorizontalAlignment = HorizontalAlignment.Right;
        time.VerticalAlignment = VerticalAlignment.Top;
        time.Margin = new Thickness(8, 0, 0, 0);

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(title);
        Grid.SetColumn(time, 1);
        head.Children.Add(time);

        var body = new StackPanel();
        body.Children.Add(head);
        body.Children.Add(summary);

        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(icon);
        Grid.SetColumn(body, 1);
        row.Children.Add(body);

        return new Border
        {
            Padding = new Thickness(3, 3, 3, 3),
            CornerRadius = new CornerRadius(0),
            Child = row,
        };
    }

    private void OnClear(object? sender, RoutedEventArgs e) => TransferJournal.ClearFinished();
}
