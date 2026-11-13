using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TalosDesk.Ssh;

namespace TalosDesk.Views;

/// <summary>
/// 左边竖条「传输」那一格的内容:全局传输流水。
///
/// 【它读的是 TransferJournal】
/// 那份流水是全局的 —— 工作区的文件传输页和会话底部的文件面板都往里写。
/// 这一栏只负责把它显示出来,不做任何调度。
/// </summary>
public partial class TransfersPanel : UserControl
{
    public TransfersPanel()
    {
        InitializeComponent();

        TransferJournal.Records.CollectionChanged += OnRecordsChanged;
        Rebuild();

        Unloaded += (_, _) => TransferJournal.Records.CollectionChanged -= OnRecordsChanged;
    }

    private void OnRecordsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 【★ 保险:重建要碰 WPF 元素,只能在 UI 线程上做】
        //
        // TransferJournal 现在自己会调度回 UI 线程,正常情况下这里已经在 UI 线程了。
        // 但这一栏订阅的是全局集合 —— 万一还有别的路径从后台线程改了它,
        // 摸 List.Children 就会抛「另一个线程拥有这个对象」,
        // 而这个异常会顺着调用栈冒到发起传输的地方,变成一句莫名其妙的「下载失败」。
        //
        // 所以这里再挡一道:不在 UI 线程就调度过去,不碰任何 WPF 元素。
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(Rebuild, DispatcherPriority.Normal);
            return;
        }

        Rebuild();
    }

    /// <summary>整份流水重新画一遍。</summary>
    ///
    /// 流水最多一百条,全量重画比做增量简单 ——
    /// 增删改三种情况都得处理,增量写起来比这一段长三倍。
    private void Rebuild()
    {
        List.Children.Clear();

        var records = TransferJournal.Records;
        Empty.Visibility = records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var record in records)
            List.Children.Add(BuildRow(record));
    }

    private Border BuildRow(TransferRecord record)
    {
        var icon = new Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 13,
            Height = 13,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Top,
            // 【必须置空 Fill】Path 的 Fill 默认是黑色,封闭几何不置空会变成黑块。
            Fill = Brushes.Transparent,
        };
        icon.SetResourceReference(Path.DataProperty, record.IsUpload ? "IconUp" : "IconTransfer");
        icon.SetResourceReference(Shape.StrokeProperty,
            record.State == "失败" ? "DangerBrush" : record.State == "完成" ? "OkBrush" : "TextFaintBrush");

        var title = new TextBlock
        {
            Text = record.Title,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var summary = new TextBlock
        {
            Text = record.Summary,
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        summary.SetResourceReference(TextBlock.ForegroundProperty,
            record.State == "失败" ? "DangerBrush" : "TextFaintBrush");

        var time = new TextBlock
        {
            Text = record.StartedAt.ToString("HH:mm:ss"),
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 0, 0, 0),
        };
        time.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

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
            CornerRadius = new CornerRadius(5),
            Child = row,
        };
    }

    private void OnClear(object sender, RoutedEventArgs e) => TransferJournal.ClearFinished();
}
