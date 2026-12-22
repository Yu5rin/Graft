using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Graft.Infra;
using Graft.Themes;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;
using Xunit;

namespace Graft.UiTests;

/// <summary>
/// メイン画面の見た目の不具合4件の回帰テスト。実際の画面を撮って見つけたもの。
///   1. 差分の行が無いブロック（E101）で、効き目の無い切り替えと空の差分欄が残り、同じ文が2か所に出る。
///   2. 接ぎ木パネルをたたむと、見出しのボタンの下端が切れる。
///   3. 接ぎ木パネルの選択中の行で、エラー文の赤が読みにくい。
///   4. 並列表示で、片側に行番号が2列ずつ出る。
/// いずれも画面の部品の実寸・実際の色を見るため、ウィンドウを表示して確かめる。
/// </summary>
public class UiPolishTests
{
    private const string Source = "def add(a, b):\n    return a + b\n";

    private static async Task<ShellHarness> ParseAsync(string search)
    {
        var h = await ShellHarness.CreateAsync(withWindow: true).ConfigureAwait(true);
        Directory.CreateDirectory(h.ProjectPath("src"));
        await File.WriteAllTextAsync(h.ProjectPath("src/calc.py"), Source).ConfigureAwait(true);
        await h.RegisterProjectAsync().ConfigureAwait(true);
        await h.ParseAsync("src/calc.py", search, "    return a - b").ConfigureAwait(true);
        h.Shell.Graft.SelectedBlock = h.Shell.Graft.Blocks[0];
        Settle(h.Window!);
        return h;
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()?.Dispose();
        }
    }

    private static DiffView ActiveDiffView(ShellHarness h)
        => h.Window!.GetVisualDescendants().OfType<DiffView>().Single(v => v.IsEffectivelyVisible);

    private static Rect BoundsIn(Visual child, Visual parent)
        => new(child.TranslatePoint(default, parent)!.Value, child.Bounds.Size);

    [AvaloniaFact(DisplayName = "差分の行が無いときは切り替えと差分欄を隠し、インライン編集が高さいっぱいに広がる")]
    public async Task 差分が無いときはインライン編集が画面を使う()
    {
        using var h = await ParseAsync("存在しない行");
        var view = ActiveDiffView(h);

        view.GetControl<RadioButton>("SideBySideRadio").IsEffectivelyVisible.Should().BeFalse();
        view.GetControl<ListBox>("DiffListBox").IsEffectivelyVisible.Should().BeFalse();

        var panel = view.GetVisualDescendants().OfType<InlineEditPanel>().Single();
        var bounds = BoundsIn(panel, view);
        bounds.Top.Should().BeApproximately(0, 1, "空いた上の領域を詰める");
        bounds.Bottom.Should().BeApproximately(view.Bounds.Height, 1, "下に余白を残さない");
        var editor = panel.GetVisualDescendants().OfType<TextBox>().Single();
        editor.Bounds.Height.Should().BeGreaterThan(220);
        BoundsIn(editor, view).Bottom.Should().BeLessThanOrEqualTo(view.Bounds.Height);

        h.Window!.GetVisualDescendants().OfType<Button>()
            .Where(b => Avalonia.Automation.AutomationProperties.GetName(b) == "タブを閉じる")
            .Should().Contain(b => b.IsEffectivelyVisible, "差分が無くてもタブの「×」で閉じられる");
    }

    [AvaloniaFact(DisplayName = "解析直後の同じエラー文は2か所に出さず、書き換えた後の再判定の結果は全文を知らせる")]
    public async Task 同じエラー文を重ねず再判定の結果は知らせる()
    {
        using var h = await ParseAsync("存在しない行");
        var edit = h.Shell.Graft.Diff.InlineEdits.Single();
        var panel = ActiveDiffView(h).GetVisualDescendants().OfType<InlineEditPanel>().Single();
        string Shown() => panel.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == "再判定結果").Text!;

        var full = edit.ResultSummary;
        h.Shell.Graft.Blocks[0].IssueText.Should().Contain(full, "一覧の行は全文を出し続ける");
        Shown().Should().Contain("[E101]").And.NotBe(full);

        edit.SearchText = "    return a + b";
        await ShellHarness.WaitUntilAsync(() => edit.IsMatchSuccessful);
        Shown().Should().Be(edit.ResultSummary).And.Contain("一致");

        edit.SearchText = string.Empty;
        await ShellHarness.WaitUntilAsync(() => !edit.IsMatchSuccessful);
        Shown().Should().Be("SEARCH部が空です");

        edit.SearchText = "やはり無い行";
        await ShellHarness.WaitUntilAsync(() => edit.ResultSummary.Contains("[E101]", StringComparison.Ordinal));
        Shown().Should().Be(edit.ResultSummary, "書き換えた後は、同じエラーでも判定し直した結果として出す");
    }

    [AvaloniaFact(DisplayName = "差分があるブロックでは切り替えと差分欄をこれまでどおり出す")]
    public async Task 差分があるときは変えない()
    {
        using var h = await ParseAsync("    return a + b");
        var view = ActiveDiffView(h);

        view.GetControl<RadioButton>("SideBySideRadio").IsEffectivelyVisible.Should().BeTrue();
        view.GetControl<ListBox>("DiffListBox").IsEffectivelyVisible.Should().BeTrue();
    }

    [AvaloniaTheory(DisplayName = "接ぎ木パネルをたたんでも、見出しのボタンが枠まで収まる")]
    [InlineData(1280, false, false)]
    [InlineData(960, false, false)]
    [InlineData(1280, true, false)]
    [InlineData(960, true, false)]
    [InlineData(1280, false, true)]
    [InlineData(960, false, true)]
    [InlineData(960, true, true)]
    public async Task たたんでもボタンが切れない(int width, bool placeRight, bool failing)
    {
        using var h = await ParseAsync("    return a + b");
        if (failing)
        {
            // 失敗ブロックも混ぜて「修正依頼文をコピー」も出た状態（ボタンが一番多い状態）にする。
            h.Clipboard.Text += ShellHarness.BuildPatch("src/calc.py", "存在しない行", "x");
            await ShellHarness.ExecuteAsync(h.Shell.Graft.PasteAndParseCommand);
        }

        h.Window!.Width = width;
        if (placeRight) h.Shell.GraftPanelPlacement = GraftPanelPlacementKind.Right;
        h.Shell.IsGraftPanelOpen = false;
        Settle(h.Window!);

        var grid = h.Window.GetControl<Grid>("EditorAreaGrid");
        var panel = h.Window.GetVisualDescendants().OfType<GraftPanel>().Single();
        var buttons = panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        buttons.Should().HaveCountGreaterThanOrEqualTo(failing ? 7 : 6);
        foreach (var button in buttons)
        {
            BoundsIn(button, grid).Bottom.Should().BeLessThanOrEqualTo(grid.Bounds.Height,
                $"「{Avalonia.Automation.AutomationProperties.GetName(button)}」の下の枠が切れてはならない");
        }
        // 失敗があって幅が足りないときは見出しが2段になる（GraftHeaderPanel）。
        var limit = failing && width < 1280 ? 80 : 40;
        grid.RowDefinitions[2].ActualHeight.Should().BeLessThanOrEqualTo(limit, "帯は見出しの分だけ");
    }

    [AvaloniaFact(DisplayName = "接ぎ木パネルの行のエラー文は、全テーマで通常・選択・hover の背景に対して4.5:1以上")]
    public async Task エラー文のコントラスト()
    {
        using var h = await ParseAsync("存在しない行");
        var panel = h.Window!.GetVisualDescendants().OfType<GraftPanel>().Single();
        var failures = new List<string>();

        foreach (var theme in Enum.GetValues<AppTheme>().Where(t => t != AppTheme.System))
        {
            ThemeManager.SetTheme(theme);
            Settle(h.Window!);
            var text = panel.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text?.Contains("[E101]", StringComparison.Ordinal) == true);
            var fg = ((ISolidColorBrush)text.Foreground!).Color;
            fg.R.Should().BeGreaterThan(fg.G, "失敗を表す赤みを保つ").And.BeGreaterThan(fg.B);

            foreach (var key in new[] { "BgSurface", "BgSelected", "BgHover" })
            {
                Application.Current!.TryFindResource(key, null, out var value).Should().BeTrue();
                var ratio = Contrast(fg, ((ISolidColorBrush)value!).Color);
                if (ratio < 4.5) failures.Add($"{theme} {key} {ratio:F2}");
            }
        }

        ThemeManager.SetTheme(AppTheme.Dark);
        failures.Should().BeEmpty();
    }

    // WCAG 2.x の相対輝度とコントラスト比。
    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
        var (hi, lo) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (hi + 0.05) / (lo + 0.05);
    }

    [AvaloniaFact(DisplayName = "並列表示は左が旧・右が新の行番号だけ、統合表示は2列。表示方式と設定の切り替えに追従する")]
    public async Task 行番号の列()
    {
        using var h = await ParseAsync("    return a + b");
        var diff = h.Shell.Graft.Diff;
        var view = ActiveDiffView(h);

        void Verify(int columns)
        {
            Settle(h.Window!);
            var cells = view.GetVisualDescendants().OfType<Grid>()
                .Where(g => g.Classes.Contains("diffCell") && g.IsEffectivelyVisible).ToList();
            cells.Should().NotBeEmpty();
            foreach (var cell in cells)
            {
                // 本文の CodeLineControl も TextBlock の派生なので除く（残るのは行番号だけ）。
                var numbers = cell.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t is not CodeLineControl && t.IsEffectivelyVisible).ToList();
                numbers.Should().HaveCount(columns);
                if (columns != 1) continue;
                var model = (DiffCellViewModel)cell.DataContext!;
                var isLeft = BoundsIn(cell, view).X < view.Bounds.Width / 2 - 20;
                numbers[0].Text.Should().Be(isLeft ? model.OldLineText : model.NewLineText);
            }
        }

        Verify(1);
        diff.IsSideBySide = false;
        Verify(2);
        diff.IsSideBySide = true;
        Verify(1);
        diff.UpdateSettings(new Settings { Syntax = new SyntaxSettings { ShowLineNumbers = false } });
        Verify(0);
    }
}
