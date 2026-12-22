using Avalonia.Controls;

namespace Graft.Views.SettingsPanels;

/// <summary>
/// 「上の説明 ／ 一覧と編集欄 ／ 下のボタン」の形のタブを、窓が低いときだけ縦にスクロールできるようにする。
///
/// ScrollViewer に入れただけでは中身の高さが無制限になり、残り全部を使う行（*）が内容の高さまで
/// 伸びてしまう（本文の長いテンプレートで欄が際限なく縦に伸びる）。そこで中身の高さを
/// 「見えている高さ」と「重ならずに済む最低の高さ」の大きい方に決める。窓が十分に高ければ
/// 見た目はスクロールを入れる前と変わらない。
/// </summary>
internal static class FillViewport
{
    public static void Attach(ScrollViewer scroll, Panel root, Control header, Control footer, double bodyMinHeight)
    {
        void Update()
        {
            if (scroll.Bounds.Height <= 0) return;
            var needed = header.DesiredSize.Height + bodyMinHeight + footer.DesiredSize.Height
                + root.Margin.Top + root.Margin.Bottom;
            var height = Math.Max(scroll.Bounds.Height, needed) - root.Margin.Top - root.Margin.Bottom;
            if (double.IsNaN(root.Height) || Math.Abs(root.Height - height) > 0.5) root.Height = height;
        }

        // 説明文は幅で折り返し方が変わるので、高さは中の部品の大きさが決まるたびに見直す。
        scroll.SizeChanged += (_, _) => Update();
        header.SizeChanged += (_, _) => Update();
        footer.SizeChanged += (_, _) => Update();
    }
}
