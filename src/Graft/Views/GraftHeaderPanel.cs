using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Graft.Views;

/// <summary>
/// 接ぎ木パネルの見出しの並べ方。幅が足りれば1段、足りなければ2段にする。
///
/// 1段に「開閉・配置切替・接ぎ木・対象の要約・修正を依頼・破棄・キューへ追加・再チェック・適用」を
/// 並べると約630px要る（Linuxの描画で実測）。右配置の幅は既定460px・最小420pxなので、以前の
/// 横1列のGridでは主ボタンの「適用」が画面の外へ出て、ウィンドウの幅に関係なく押せなかった。
///
/// XAMLで開閉状態や配置（右／下）を見て切り替えないのは、下配置でもサイドビューを広げたりウィンドウを
/// 狭めたりすると足りなくなるため。実際の幅だけで決める。ボタンを2組用意して出し分けず、1組の
/// まま置き場所だけを変えるので、F6の停留先（適用ボタン）・ツールチップ・無効の理由・読み上げの
/// 名前はそのまま働く。Gridの行・列の付け替えにしないのは、下段の折り返しがGridでは書けないため
/// （Windowsは字体の幅が違うので、4つのボタンが下段の1行に収まる前提にもしない）。
///
/// 子は次の順で置くこと: 先頭の3つ（開閉・配置切替・見出し）、要約、中ほどの操作ボタン、
/// 末尾の主ボタン。1段か2段かは子の望む幅と与えられた幅だけで決まり、結果が与えられる幅を
/// 変えないので、境目で1段と2段を行き来する（レイアウトが循環する）ことはない。
/// </summary>
public class GraftHeaderPanel : Panel
{
    private const int LeadingCount = 3;
    private const int SummaryIndex = LeadingCount;

    // 1段のままにするために要約へ最低限残す幅。省略記号（…）1つ分。これ以上を求めると、
    // ボタンがすべて収まっている下配置（幅960で要約は約14px）まで2段に変わってしまう。
    private const double SummaryMinWidth = 12;

    // 2段のときの段の間と、下段の下の余白。ボタンの枠が上段・パネル本体の枠と接しない最小限。
    private const double RowGap = 4;

    private bool IsTwoRows(double width)
    {
        var needed = Math.Min(Children[SummaryIndex].DesiredSize.Width, SummaryMinWidth);
        for (var i = 0; i < Children.Count; i++)
        {
            if (i != SummaryIndex) needed += Children[i].DesiredSize.Width;
        }

        // 端数の丸めで境目が揺れないよう、0.5px未満の不足は「足りる」とみなす。
        return needed > width + 0.5;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var fixedWidth = 0.0;
        var height = 0.0;
        for (var i = 0; i < Children.Count; i++)
        {
            if (i == SummaryIndex) continue;
            Children[i].Measure(Size.Infinity);
            fixedWidth += Children[i].DesiredSize.Width;
            height = Math.Max(height, Children[i].DesiredSize.Height);
        }

        var summary = Children[SummaryIndex];
        summary.Measure(Size.Infinity);
        var width = availableSize.Width;
        var twoRows = IsTwoRows(width);
        UpdateTabOrder(twoRows);

        if (!twoRows)
        {
            // 省略記号は、測るときに狭い幅を渡して初めて付く。
            var rest = double.IsFinite(width) ? Math.Max(0, width - fixedWidth) : double.PositiveInfinity;
            summary.Measure(new Size(rest, double.PositiveInfinity));
            height = Math.Max(height, summary.DesiredSize.Height);
            var total = fixedWidth + summary.DesiredSize.Width;
            return new Size(double.IsFinite(width) ? Math.Min(total, width) : total, height);
        }

        summary.Measure(new Size(SummaryWidthInTwoRows(width), double.PositiveInfinity));
        var (topHeight, lowerHeight) = LayoutRows(width, arrange: false);
        return new Size(width, topHeight + RowGap + lowerHeight + RowGap);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (IsTwoRows(finalSize.Width))
        {
            LayoutRows(finalSize.Width, arrange: true);
            return finalSize;
        }

        // 1段は、以前のGrid（Auto列と要約の*列）と同じ置き方。高さは帯いっぱいを渡す。
        var rest = finalSize.Width;
        for (var i = 0; i < Children.Count; i++)
        {
            if (i != SummaryIndex) rest -= Children[i].DesiredSize.Width;
        }

        var x = 0.0;
        for (var i = 0; i < Children.Count; i++)
        {
            var w = i == SummaryIndex ? Math.Max(0, rest) : Children[i].DesiredSize.Width;
            Children[i].Arrange(new Rect(x, 0, w, finalSize.Height));
            x += w;
        }

        return finalSize;
    }

    private double SummaryWidthInTwoRows(double width)
    {
        var rest = width - Children[^1].DesiredSize.Width;
        for (var i = 0; i < LeadingCount; i++) rest -= Children[i].DesiredSize.Width;
        return Math.Max(0, rest);
    }

    /// <summary>2段の配置を計算する（<paramref name="arrange"/>がtrueなら子も置く）。戻り値は上段と下段の高さ。</summary>
    private (double Top, double Lower) LayoutRows(double width, bool arrange)
    {
        var primary = Children[^1];

        // 上段。帯の最小の高さは1段のときと同じにして、上段の見た目の位置が変わらないようにする。
        var top = this.TryFindResource("PaneHeaderHeight", out var value) && value is double min ? min : 0;
        for (var i = 0; i <= LeadingCount; i++) top = Math.Max(top, Children[i].DesiredSize.Height);
        top = Math.Max(top, primary.DesiredSize.Height);

        if (arrange)
        {
            var x = 0.0;
            for (var i = 0; i < LeadingCount; i++)
            {
                var w = Children[i].DesiredSize.Width;
                Children[i].Arrange(new Rect(x, 0, w, top));
                x += w;
            }

            Children[SummaryIndex].Arrange(new Rect(x, 0, SummaryWidthInTwoRows(width), top));
            var primaryWidth = primary.DesiredSize.Width;
            primary.Arrange(new Rect(Math.Max(0, width - primaryWidth), 0, primaryWidth, top));
        }

        // 下段。XAMLの順に左から詰め、入らないボタンから次の行へ送る。
        var left = 0.0;
        var rowTop = 0.0;
        var rowHeight = 0.0;
        for (var i = SummaryIndex + 1; i < Children.Count - 1; i++)
        {
            var size = Children[i].DesiredSize;
            if (left > 0 && left + size.Width > width + 0.5)
            {
                left = 0;
                rowTop += rowHeight + RowGap;
                rowHeight = 0;
            }

            if (arrange) Children[i].Arrange(new Rect(left, top + RowGap + rowTop, size.Width, size.Height));
            left += size.Width;
            rowHeight = Math.Max(rowHeight, size.Height);
        }

        return (top, rowTop + rowHeight);
    }

    // 2段では「適用」が右上へ移るので、Tabの順も上段→下段にする。下段のボタンのTabIndexを後ろへ
    // 回すだけで、子の並び（＝読み上げや描画の木）は変えない。XAML側でTabNavigation="Local"にして
    // いるのは、この番号がウィンドウ全体の順ではなく見出しの中だけで効くようにするため。
    // 1段では全部0に戻るので、並んでいる順（左から右）のままになる。
    private void UpdateTabOrder(bool twoRows)
    {
        for (var i = 0; i < Children.Count; i++)
        {
            var lower = twoRows && i > SummaryIndex && i < Children.Count - 1;
            KeyboardNavigation.SetTabIndex((InputElement)Children[i], lower ? 1 : 0);
        }
    }
}
