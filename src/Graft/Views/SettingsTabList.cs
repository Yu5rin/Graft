using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace Graft.Views;

/// <summary>
/// 設定画面の左のタブ一覧の「検索」と「区切りの見出し」。
///
/// 【検索語は画面の文言から集める】 手書きのキーワード一覧を別に持つと、項目を足したときに食い違う。
/// 各タブの中身は XAML の読み込みで論理ツリーまでは出来ているので、表示したことのないタブも、
/// 閉じた折りたたみの中も、そこから項目名と説明文を拾える。IsVisible=false の部分（この環境では
/// 出ない欄）は拾わない。吹き出し（HelpTip）の長い説明は、当たりすぎるので対象にしない。
///
/// 【見出し】 TabItem を増やすと矢印キーの移動やタブの数に影響するため、見出しは一覧に重ねた
/// 別の層に描き、区切りの先頭のタブに上の余白を空ける。読み上げの対象からも外す。
/// </summary>
public sealed class SettingsTabList
{
    /// <summary>このタブから始まる区切りの見出し。</summary>
    public static readonly AttachedProperty<string?> HeadingProperty =
        AvaloniaProperty.RegisterAttached<SettingsTabList, TabItem, string?>("Heading");

    public static string? GetHeading(TabItem item) => item.GetValue(HeadingProperty);

    public static void SetHeading(TabItem item, string? value) => item.SetValue(HeadingProperty, value);

    private const double HeadingHeight = 24;

    private readonly TabControl _tabs;
    private readonly Canvas _layer;
    // 区切りの見出しごとの、その区切りに属するタブ。
    private readonly List<(TextBlock Label, List<TabItem> Items)> _groups = new();

    public SettingsTabList(TabControl tabs, Canvas headingLayer)
    {
        _tabs = tabs;
        _layer = headingLayer;
        _layer.Children.Clear();

        foreach (var item in tabs.Items.OfType<TabItem>())
        {
            if (GetHeading(item) is { } heading)
            {
                var label = new TextBlock { Text = heading, IsHitTestVisible = false };
                label.Classes.Add("tabGroupHeading");
                AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
                _groups.Add((label, new List<TabItem>()));
                _layer.Children.Add(label);
            }
            if (_groups.Count > 0) _groups[^1].Items.Add(item);
        }

        ApplyMargins();
        _layer.LayoutUpdated += (_, _) => PlaceHeadings();
    }

    /// <summary>
    /// 検索語に当たるタブだけを残し、最初の該当タブを開く。空なら全部戻す（開いているタブは変えない）。
    /// </summary>
    /// <returns>1つでも残れば true。</returns>
    public bool Filter(string? query)
    {
        var terms = (query ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .ToList();
        var items = _tabs.Items.OfType<TabItem>().ToList();

        foreach (var item in items)
        {
            var text = terms.Count == 0 ? string.Empty : Normalize(CollectText(item));
            item.IsVisible = terms.All(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        ApplyMargins();
        var first = items.FirstOrDefault(i => i.IsVisible);
        if (terms.Count > 0 && first is not null) _tabs.SelectedItem = first;
        return first is not null;
    }

    private void ApplyMargins()
    {
        foreach (var (label, items) in _groups)
        {
            var first = items.FirstOrDefault(i => i.IsVisible);
            label.IsVisible = first is not null;
            foreach (var item in items)
            {
                item.Margin = item == first ? new Thickness(0, HeadingHeight, 0, 0) : default;
            }
        }
    }

    private void PlaceHeadings()
    {
        foreach (var (label, items) in _groups)
        {
            var first = items.FirstOrDefault(i => i.IsVisible);
            if (first is null) continue;
            var top = first.Bounds.Y - HeadingHeight + 6;
            if (Canvas.GetTop(label) != top) Canvas.SetTop(label, top);
        }
    }

    /// <summary>全角と半角、空白の有無の違いで取りこぼさないようにそろえる。</summary>
    private static string Normalize(string text)
        => string.Concat(text.Normalize(System.Text.NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)));

    /// <summary>タブの見出しと、中身の項目名・説明文をつなげた文字列。</summary>
    public static string CollectText(TabItem item)
    {
        var parts = new List<string>();
        if (item.Header is string header) parts.Add(header);
        if (item.Content is ILogical content) Collect(content, parts);
        return string.Join('\n', parts);
    }

    private static void Collect(ILogical node, List<string> parts)
    {
        if (node is Control { IsVisible: false }) return;

        switch (node)
        {
            case TextBlock { Text: { Length: > 0 } text }:
                parts.Add(text);
                break;
            case HeaderedContentControl { Header: string header }:
                parts.Add(header);
                break;
        }
        if (node is ContentControl { Content: string label }) parts.Add(label);

        foreach (var child in node.GetLogicalChildren()) Collect(child, parts);
    }
}
