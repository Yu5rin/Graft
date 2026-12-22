using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Graft.Infra;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;
using Xunit;

namespace Graft.UiTests;

/// <summary>
/// 接ぎ木パネルを右に置くと、見出しの「適用」が画面の外へ出て押せなかった不具合の回帰テスト。
/// 原因は2つ: 見出しが横1列で約630px要るのにパネルは420〜460px、固定幅の列は縮まないので
/// 幅960ではパネル自体もウィンドウから約20pxはみ出していた。
/// どちらも部品の実寸を見るため、ウィンドウを表示して確かめる。
/// </summary>
public class GraftPanelNarrowHeaderTests
{
    // 見出しの操作ボタン（読み上げの名前）。末尾が主ボタンの「適用」。
    private static readonly string[] Actions =
    {
        "失敗ブロックの修正依頼文をコピー", "解析結果を破棄", "現在の解析結果をパッチキューへ追加",
        "適用できるかを再チェック", "適用を実行",
    };

    // failing=true は失敗ブロックを含むパッチ。「修正依頼文をコピー」も出て、見出しが最も幅を取る状態になる。
    private static async Task<ShellHarness> ParseAsync(int width, bool right, bool failing = true)
    {
        var h = await ShellHarness.CreateAsync(withWindow: true).ConfigureAwait(true);
        Directory.CreateDirectory(h.ProjectPath("src"));
        await File.WriteAllTextAsync(h.ProjectPath("src/calc.py"), "def add(a, b):\n    return a + b\n").ConfigureAwait(true);
        await h.RegisterProjectAsync().ConfigureAwait(true);
        h.Clipboard.Text = ShellHarness.BuildPatch("src/calc.py", "    return a + b", "    return a - b")
            + (failing ? ShellHarness.BuildPatch("src/calc.py", "存在しない行", "x") : string.Empty);
        await ShellHarness.ExecuteAsync(h.Shell.Graft.PasteAndParseCommand).ConfigureAwait(true);
        h.Window!.Width = width == 0 ? h.Window.MinWidth : width;
        if (right) h.Shell.GraftPanelPlacement = GraftPanelPlacementKind.Right;
        h.Shell.IsGraftPanelOpen = true;
        Settle(h.Window);
        return h;
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()?.Dispose();
        }
    }

    private static GraftPanel Panel(ShellHarness h) => h.Window!.GetVisualDescendants().OfType<GraftPanel>().Single();

    private static Button ButtonNamed(ShellHarness h, string name)
        => Panel(h).GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);

    private static Rect BoundsIn(Visual child, Visual parent)
        => new(child.TranslatePoint(default, parent)!.Value, child.Bounds.Size);

    private static ColumnDefinition SideColumn(ShellHarness h) => h.Window!.GetControl<Grid>("BodyGrid").ColumnDefinitions[1];

    private static ColumnDefinition PanelColumn(ShellHarness h)
        => h.Window!.GetControl<Grid>("EditorAreaGrid").ColumnDefinitions[2];

    private static void DragHorizontally(ShellHarness h, string splitterName, double delta)
    {
        var window = h.Window!;
        var splitter = window.GetControl<GridSplitter>(splitterName);
        var from = BoundsIn(splitter, window).Center;
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        for (var i = 1; i <= 10; i++)
        {
            window.MouseMove(from + new Vector(delta * i / 10, 0));
            Dispatcher.UIThread.RunJobs();
        }

        window.MouseUp(from + new Vector(delta, 0), MouseButton.Left);
        Settle(window);
    }

    private static void AssertEverythingReachable(ShellHarness h)
    {
        var window = h.Window!;
        var panel = Panel(h);
        BoundsIn(panel, window).Right.Should().BeLessThanOrEqualTo(window.Bounds.Width + 0.5, "パネルはウィンドウに収まる");
        foreach (var name in Actions)
        {
            if (!h.Shell.Graft.HasFailedBlocks && name == Actions[0])
            {
                ButtonNamed(h, name).IsVisible.Should().BeFalse("失敗が無ければ修正依頼文のボタンは出さない");
                continue;
            }

            ButtonNamed(h, name).IsVisible.Should().BeTrue(name);
            var button = ButtonNamed(h, name);
            var bounds = BoundsIn(button, panel);
            bounds.Left.Should().BeGreaterThanOrEqualTo(0, name);
            bounds.Right.Should().BeLessThanOrEqualTo(panel.Bounds.Width + 0.5, $"「{name}」の右端が切れてはならない");
            bounds.Bottom.Should().BeLessThanOrEqualTo(panel.Bounds.Height + 0.5, $"「{name}」の下端が切れてはならない");
            BoundsIn(button, window).Right.Should().BeLessThanOrEqualTo(window.Bounds.Width + 0.5, name);
            BoundsIn(button, window).Bottom.Should().BeLessThanOrEqualTo(window.Bounds.Height + 0.5, name);
            button.Bounds.Width.Should().BeApproximately(button.DesiredSize.Width - button.Margin.Left - button.Margin.Right, 1,
                $"「{name}」は縮めて押し込まない");
        }
    }

    [AvaloniaTheory(DisplayName = "右配置では、どの幅でも「適用」と操作ボタン全体がウィンドウ内にある")]
    [InlineData(0)]
    [InlineData(960)]
    [InlineData(1280)]
    [InlineData(1600)]
    public async Task 右配置でボタンが収まる(int width)
    {
        using var h = await ParseAsync(width, right: true);

        AssertEverythingReachable(h);
        var apply = BoundsIn(ButtonNamed(h, "適用を実行"), Panel(h));
        apply.Right.Should().BeApproximately(Panel(h).Bounds.Width - 8, 1, "2段では適用を右端に置く");
        apply.Bottom.Should().BeLessThanOrEqualTo(BoundsIn(ButtonNamed(h, "解析結果を破棄"), Panel(h)).Top, "ほかの操作は下段");
    }

    [AvaloniaTheory(DisplayName = "幅の足りる下配置は、これまでどおり1段")]
    [InlineData(960, false)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public async Task 広い下配置は1段(int width, bool failing)
    {
        using var h = await ParseAsync(width, right: false, failing);

        AssertEverythingReachable(h);
        var tops = Actions.Where(n => ButtonNamed(h, n).IsVisible)
            .Select(n => BoundsIn(ButtonNamed(h, n), Panel(h)).Top).Distinct().ToList();
        tops.Should().ContainSingle("全部が同じ段に並ぶ");
        BoundsIn(ButtonNamed(h, "接ぎ木パネルの開閉"), Panel(h)).Top.Should().Be(tops[0]);
    }

    [AvaloniaFact(DisplayName = "失敗がある幅960の下配置でも、ボタンは全部収まる")]
    public async Task 失敗がある最小幅の下配置でも収まる()
    {
        using var h = await ParseAsync(960, right: false);

        AssertEverythingReachable(h);
    }

    [AvaloniaFact(DisplayName = "サイドビューを広げた幅960でも、右配置のパネルと下配置の見出しが収まる")]
    public async Task サイドビューを広げても収まる()
    {
        using var h = await ParseAsync(960, right: false);
        DragHorizontally(h, "SideViewSplitter", 400);
        SideColumn(h).Width.Value.Should().BeGreaterThan(500);
        AssertEverythingReachable(h); // 下配置でも狭ければ2段になる。

        h.Shell.GraftPanelPlacement = GraftPanelPlacementKind.Right;
        Settle(h.Window!);
        AssertEverythingReachable(h);
        PanelColumn(h).ActualWidth.Should().Be(420);

        // 右配置で展開中は、サイドビューの境界をドラッグしてもパネルを押し出せない。
        DragHorizontally(h, "SideViewSplitter", 400);
        AssertEverythingReachable(h);

        // たたんで狭いときは2段になってよいが、ボタンは切れない。
        h.Shell.IsGraftPanelOpen = false;
        h.Window!.Width = 960;
        Settle(h.Window);
        AssertEverythingReachable(h);
    }

    [AvaloniaFact(DisplayName = "画面に収めるために縮めた幅は記憶せず、広げると元の幅へ戻る")]
    public async Task 縮めた幅で記憶を上書きしない()
    {
        using var h = await ParseAsync(1600, right: true);
        DragHorizontally(h, "SideViewSplitter", 140); // 260 → 400
        DragHorizontally(h, "GraftSplitterRight", -100); // 460 → 560
        var side = SideColumn(h).Width.Value;
        var panel = PanelColumn(h).Width.Value;
        side.Should().BeApproximately(400, 1);
        panel.Should().BeApproximately(560, 1);

        h.Window!.Width = 960;
        Settle(h.Window);
        PanelColumn(h).Width.Value.Should().Be(420);
        SideColumn(h).Width.Value.Should().BeLessThan(side);

        // 縮んでいる間の折りたたみ・配置の切り替えでも、記憶は変わらない。
        h.Shell.IsGraftPanelOpen = false;
        Settle(h.Window);
        h.Shell.IsGraftPanelOpen = true;
        h.Shell.ToggleGraftPanelPlacementCommand.Execute(null);
        h.Shell.ToggleGraftPanelPlacementCommand.Execute(null);
        h.Shell.SelectSideView(h.Shell.SelectedSideView); // 表示中のビューを選び直すと畳む。
        h.Shell.SelectSideView(h.Shell.SelectedSideView);
        Settle(h.Window);

        h.Window.Width = 1600;
        Settle(h.Window);
        SideColumn(h).Width.Value.Should().BeApproximately(side, 1);
        PanelColumn(h).Width.Value.Should().BeApproximately(panel, 1);

        h.Window.Width = 960;
        Settle(h.Window);
        h.Window.Close();
        var saved = h.Shell.Graft.GetCurrentPaneLayout();
        saved.SideViewWidth.Should().BeApproximately(side, 1, "layout.jsonへは利用者の幅を保存する");
        saved.GraftPanelWidth.Should().BeApproximately(panel, 1);
    }

    [AvaloniaFact(DisplayName = "幅が縮んでいる間に利用者がドラッグした幅は、新しい幅として記憶する")]
    public async Task 縮んでいる間のドラッグは記憶する()
    {
        // 右配置ではエディタの下限（290px）を残すので、960だとパネルは最小の420pxまで縮む。
        // 縮みつつドラッグもできる幅（440px）になる1060で確かめる。
        using var h = await ParseAsync(1060, right: true);
        var clamped = PanelColumn(h).Width.Value;
        clamped.Should().BeLessThan(460).And.BeGreaterThan(430);

        DragHorizontally(h, "GraftSplitterRight", 10);
        h.Window!.Width = 1600;
        Settle(h.Window);

        PanelColumn(h).Width.Value.Should().BeApproximately(clamped - 10, 1);
    }

    [AvaloniaFact(DisplayName = "2段のときのTabの順は、上段（適用まで）から下段へ。1段では左から右")]
    public async Task Tabの順()
    {
        using var h = await ParseAsync(1600, right: true);
        var window = h.Window!;

        List<string> Walk()
        {
            ButtonNamed(h, "接ぎ木パネルの開閉").Focus(NavigationMethod.Tab);
            var names = new List<string>();
            for (var i = 0; i < 6; i++)
            {
                window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                names.Add(AutomationProperties.GetName((Control)window.FocusManager!.GetFocusedElement()!)!);
            }

            return names;
        }

        const string Placement = "接ぎ木パネルの配置切り替え（下／右）";
        Walk().Should().Equal(Placement, Actions[4], Actions[0], Actions[1], Actions[2], Actions[3]);

        h.Shell.ToggleGraftPanelPlacementCommand.Execute(null);
        Settle(window);
        Walk().Should().Equal(Placement, Actions[0], Actions[1], Actions[2], Actions[3], Actions[4]);
    }

    [AvaloniaFact(DisplayName = "境目の前後の幅を1pxずつ変えても、ボタンは収まり、1段と2段は1回だけ切り替わる")]
    public async Task 境目で行き来しない()
    {
        using var h = await ParseAsync(1600, right: true);
        var rows = new List<bool>();
        // 切り替わる幅はフォントで変わる（日本語フォントの無いCIのLinuxでは、600pxでもう1段だった）。
        // そこで特定の幅を前提にせず、パネルの最小幅（420px）から十分に広い900pxまでを通して調べる。
        for (var width = 420; width <= 900; width++)
        {
            PanelColumn(h).Width = new GridLength(width);
            Settle(h.Window!);
            AssertEverythingReachable(h);
            rows.Add(BoundsIn(ButtonNamed(h, "解析結果を破棄"), Panel(h)).Top
                > BoundsIn(ButtonNamed(h, "接ぎ木パネルの開閉"), Panel(h)).Top + 1);
        }

        rows.First().Should().BeTrue();
        rows.Last().Should().BeFalse();
        rows.Zip(rows.Skip(1)).Count(p => p.First != p.Second).Should().Be(1);
    }
}
