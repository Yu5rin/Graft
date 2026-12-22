using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Graft.ViewModels;

namespace Graft.Views;

/// <summary>
/// 仕様書8.7: マッチ失敗ブロックのSEARCH部インライン編集パネル。
/// DataContext に <see cref="Graft.ViewModels.InlineEditViewModel"/> を受け取る。
/// </summary>
public partial class InlineEditPanel : UserControl
{
    // これより狭いと左右に並べた欄がどちらも読めないので、上下に積む。
    private const double NarrowWidth = 480;

    // 高さいっぱいに伸ばすときの、編集欄の下限（左右に並べる場合／上下に積む場合）。
    private const double MinEditHeight = 150;
    private const double MinStackedEditHeight = 260;

    public InlineEditPanel()
    {
        InitializeComponent();
        SizeChanged += (_, _) => ApplyWidth();
        DataContextChanged += (_, _) => ScrollToNearest();
        AttachedToVisualTree += (_, _) => ScrollToNearest();
        // 接ぎ木パネルの開閉やウィンドウの大きさの変更で欄の高さが変わると、送った位置のままでは
        // 似た箇所が画面の外に残る。欄の大きさが決まるたびに送り直す。
        FileList.SizeChanged += (_, _) => ScrollToNearest();
    }

    /// <summary>重ならずに表示できる最小の高さ。これより低い器ではスクロールする。</summary>
    internal double MinimumFillHeight
        => Header.DesiredSize.Height + ResultRow.DesiredSize.Height
           + (Classes.Contains("narrow") ? MinStackedEditHeight : MinEditHeight)
           + 2 * (this.TryFindResource("SpacingMdThickness", out var t) && t is Thickness m ? m.Top : 8) + 1;

    private void ApplyWidth()
    {
        var narrow = Bounds.Width > 0 && Bounds.Width < NarrowWidth;
        if (narrow == Classes.Contains("narrow")) return;
        Classes.Set("narrow", narrow);

        EditArea.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,3,*");
        EditArea.RowDefinitions = new RowDefinitions(narrow ? "*,3,*" : "*");
        Grid.SetColumn(SearchSide, 0);
        Grid.SetRow(SearchSide, 0);
        Grid.SetColumn(Divider, narrow ? 0 : 1);
        Grid.SetRow(Divider, narrow ? 1 : 0);
        Grid.SetColumn(FileSide, narrow ? 0 : 2);
        Grid.SetRow(FileSide, narrow ? 2 : 0);
        FileSide.Margin = narrow ? new Thickness(0, 8, 0, 0) : new Thickness(8, 0, 0, 0);
        ScrollToNearest();
    }

    /// <summary>実ファイルの欄を、似た箇所の少し上が先頭に来る位置へ送る。</summary>
    private void ScrollToNearest()
    {
        var ui = Dispatcher.UIThread; // 捕捉してから使う（DispatcherUIThreadUsageGuardTests の作法）。
        ui.Post(() =>
        {
            if (DataContext is not InlineEditViewModel { HasNearest: true } vm) return;

            // 先に下側を見せてから上側を見せると、似た箇所の全体（と前の2行）が欄の上の方に来る。
            var last = Math.Min(vm.FileLines.Count - 1, vm.NearestStartIndex + vm.NearestLineCount + 4);
            FileList.ScrollIntoView(last);
            FileList.UpdateLayout();
            FileList.ScrollIntoView(Math.Max(0, vm.NearestStartIndex - 2));
        }, DispatcherPriority.Background);
    }
}
