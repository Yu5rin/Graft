using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Graft.ViewModels;

namespace Graft.Views;

/// <summary>
/// 全文検索の結果1行。区切りごとの<see cref="Run"/>を並べ、一致箇所すべてを塗って太字にする。
/// Inlinesはバインドできないため、TextBlockを派生して組み立てる。
/// </summary>
public sealed class SearchLineTextBlock : TextBlock
{
    public static readonly StyledProperty<IReadOnlyList<SearchLineSegment>?> SegmentsProperty =
        AvaloniaProperty.Register<SearchLineTextBlock, IReadOnlyList<SearchLineSegment>?>(nameof(Segments));

    public IReadOnlyList<SearchLineSegment>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    // 派生しても見た目はTextBlockのスタイルに従わせる。
    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SegmentsProperty || Inlines is null) return;

        Inlines.Clear();
        foreach (var segment in Segments ?? Array.Empty<SearchLineSegment>())
        {
            var run = new Run(segment.Text);
            if (segment.IsMatch)
            {
                run.FontWeight = FontWeight.SemiBold;
                // エディタ内検索と同じ一致色。選択中の行の塗り（BgSelected）の上でも見分けられる。
                run[!TextElement.BackgroundProperty] = this.GetResourceObservable("SearchMatch").ToBinding();
                run[!TextElement.ForegroundProperty] = this.GetResourceObservable("TextPrimary").ToBinding();
            }
            Inlines.Add(run);
        }
    }
}
