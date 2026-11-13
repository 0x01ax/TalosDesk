using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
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

    private void OnRecordsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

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
