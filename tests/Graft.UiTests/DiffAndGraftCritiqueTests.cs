using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Graft.Core;
using Graft.Infra;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;
using Xunit;

namespace Graft.UiTests;

/// <summary>
/// 画面の批評（差分・直し画面・接ぎ木パネル・適用後の通知）で直した不具合の回帰テスト。
/// 部品の実寸を見るため、ウィンドウを表示して確かめる。
/// </summary>
public class DiffAndGraftCritiqueTests
{
    private const string Source = "def f():\n    a = 1\n    total = a + 10\n    gone = 2\n    return total\n";

    private static async Task<ShellHarness> CreateAsync(int width, int height, bool right, string patch)
    {
        var h = await ShellHarness.CreateAsync(withWindow: true).ConfigureAwait(true);
        await File.WriteAllTextAsync(h.ProjectPath("a.py"), Source).ConfigureAwait(true);
        await h.RegisterProjectAsync().ConfigureAwait(true);
        h.Window!.Width = width;
        h.Window.Height = height;
        if (right) h.Shell.GraftPanelPlacement = GraftPanelPlacementKind.Right;
        h.Clipboard.Text = patch;
        await ShellHarness.ExecuteAsync(h.Shell.Graft.PasteAndParseCommand).ConfigureAwait(true);
        h.Shell.IsGraftPanelOpen = true;
        await SettleAsync(h).ConfigureAwait(true);
        return h;
    }

    private static async Task SettleAsync(ShellHarness h)
    {
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(20).ConfigureAwait(true);
            Dispatcher.UIThread.RunJobs();
            h.Window!.CaptureRenderedFrame()?.Dispose();
        }
    }

    private static string Mismatch => ShellHarness.BuildPatch("a.py", "    total = a + 100", "    total = a + 20");

    private static T Find<T>(Visual root, Func<T, bool>? predicate = null) where T : Control
        => root.GetVisualDescendants().OfType<T>().First(c => c.IsEffectivelyVisible && (predicate?.Invoke(c) ?? true));

    private static Rect BoundsIn(Visual child, Visual parent)
        => new(child.TranslatePoint(default, parent)!.Value, child.Bounds.Size);

    [AvaloniaTheory(DisplayName = "F1・F2: 最小の窓でも直し画面の段が重ならず、ボタンは横にはみ出さない")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 直し画面が重ならない(bool right)
    {
        using var h = await CreateAsync(960, 600, right, Mismatch);
        var view = Find<DiffView>(h.Window!);
        var panel = Find<InlineEditPanel>(view);
        var header = panel.GetControl<Grid>("Header");
        var result = panel.GetControl<Border>("ResultRow");
        var edit = panel.GetControl<Grid>("EditArea");

        BoundsIn(header, panel).Bottom.Should().BeLessThanOrEqualTo(BoundsIn(result, panel).Top + 0.5);
        BoundsIn(result, panel).Bottom.Should().BeLessThanOrEqualTo(BoundsIn(edit, panel).Top + 0.5);
        edit.Bounds.Height.Should().BeGreaterThanOrEqualTo(150 - 0.5);
        foreach (var name in new[] { "AdoptButton", "UseNearestButton" })
        {
            var button = panel.GetControl<Button>(name);
            var bounds = BoundsIn(button, view);
            bounds.Left.Should().BeGreaterThanOrEqualTo(0, name);
            bounds.Right.Should().BeLessThanOrEqualTo(view.Bounds.Width + 0.5, name);
        }

        if (right)
        {
            view.Bounds.Width.Should().BeGreaterThanOrEqualTo(287, "右配置でもエディタ側の幅を残す");
            var search = panel.GetControl<DockPanel>("SearchSide");
            var file = panel.GetControl<DockPanel>("FileSide");
            BoundsIn(file, panel).Top.Should().BeGreaterThanOrEqualTo(BoundsIn(search, panel).Bottom, "狭い幅では上下に積む");
            search.Bounds.Width.Should().BeGreaterThan(200);
        }
    }

    [AvaloniaFact(DisplayName = "F7: 窓を低くして欄の高さが変わっても、似た箇所は見えたまま")]
    public async Task 欄を縮めても似た箇所が見える()
    {
        var source = string.Concat(Enumerable.Range(1, 60).Select(i => $"v{i} = {i}\n")) + "total = a + 10\n";
        using var h = await CreateAsync(1280, 900, right: false, Mismatch).ConfigureAwait(true);
        await File.WriteAllTextAsync(h.ProjectPath("a.py"), source).ConfigureAwait(true);
        await ShellHarness.ExecuteAsync(h.Shell.Graft.PasteAndParseCommand).ConfigureAwait(true);
        await SettleAsync(h).ConfigureAwait(true);

        foreach (var height in new[] { 900, 600, 800 })
        {
            h.Window!.Height = height;
            await SettleAsync(h).ConfigureAwait(true);
            var list = Find<InlineEditPanel>(h.Window!).GetControl<ListBox>("FileList");
            var nearest = list.GetVisualDescendants().OfType<ListBoxItem>()
                .SingleOrDefault(i => i.DataContext is FileLineViewModel { IsNearest: true });
            nearest.Should().NotBeNull($"高さ{height}で似た行が並んでいる");
            var bounds = BoundsIn(nearest!, list);
            bounds.Top.Should().BeGreaterThanOrEqualTo(-1, $"高さ{height}");
            bounds.Bottom.Should().BeLessThanOrEqualTo(list.Bounds.Height + 1, $"高さ{height}");
        }
    }

    [AvaloniaFact(DisplayName = "F2: 狭い差分は並列の設定を変えずに統合表示にし、広げると並列へ戻る")]
    public async Task 狭い差分は統合表示()
    {
        using var h = await CreateAsync(960, 600, right: true, ShellHarness.BuildPatch("a.py", "    gone = 2", "    kept = 3"));
        var vm = h.Shell.Graft.Diff;

        vm.IsSideBySide.Should().BeTrue("利用者の設定は変えない");
        vm.EffectiveSideBySide.Should().BeFalse();
        vm.Lines.Should().OnlyContain(l => l.Right == null);

        h.Window!.Width = 1600;
        h.Shell.GraftPanelPlacement = GraftPanelPlacementKind.Bottom;
        await SettleAsync(h);
        vm.EffectiveSideBySide.Should().BeTrue();
        vm.Lines.Should().OnlyContain(l => l.Right != null);
    }

    [AvaloniaFact(DisplayName = "F3: 追加・削除の行に背景色が付く")]
    public async Task 差分の行に色が付く()
    {
        using var h = await CreateAsync(1280, 800, right: false, ShellHarness.BuildPatch("a.py", "    gone = 2", "    kept = 3"));
        var cells = Find<DiffView>(h.Window!).GetVisualDescendants().OfType<Grid>()
            .Where(g => g.Classes.Contains("diffCell") && g.IsEffectivelyVisible).ToList();

        foreach (var (cls, key) in new[] { ("added", "DiffAddBg"), ("removed", "DiffDelBg") })
        {
            Application.Current!.TryFindResource(key, h.Window!.ActualThemeVariant, out var expected).Should().BeTrue();
            var cell = cells.First(c => c.Classes.Contains(cls));
            ((ISolidColorBrush)cell.Background!).Color.Should().Be(((ISolidColorBrush)expected!).Color, cls);
        }
    }

    [AvaloniaFact(DisplayName = "F6・F13・F37: 不一致の行は利用者の言葉を先にし、行番号はAIの回答の行と示し、コードは末尾に置く")]
    public async Task 不一致の文()
    {
        using var h = await CreateAsync(1280, 800, right: false, Mismatch);
        var block = h.Shell.Graft.Blocks.Single();

        block.IssueLines[0].Should().StartWith("変更前のコード").And.Contain("AIの回答の").And.Contain("[E101]");
        block.ShowsLineCounts.Should().BeFalse("失敗した行の +0 -0 は出さない");
        block.AutomationName.Should().NotContain("+0");
        var list = Find<GraftPanel>(h.Window!).ListBoxElement;
        list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text)
            .Should().NotContain("+0 -0");
    }

    [AvaloniaFact(DisplayName = "F7: 似た行へ色を付け、「ここに合わせる」で一致して適用に含められる")]
    public async Task ここに合わせる()
    {
        using var h = await CreateAsync(1280, 800, right: false, Mismatch);
        var vm = h.Shell.Graft.Diff.InlineEdits.Single();

        vm.FileLines.Where(l => l.IsNearest).Select(l => l.LineNumberText).Should().Equal("3");
        vm.FileContentCaption.Should().Contain("3行目");
        vm.UseNearestCommand.Execute(null);
        vm.SearchText.Should().Be("    total = a + 10");
        await ShellHarness.WaitUntilAsync(() => vm.CanAdopt);
        vm.CanAdopt.Should().BeTrue();
    }

    [AvaloniaFact(DisplayName = "F9: 解析結果が無い間は結果への操作ボタンを出さず、F6の巡回も止まらない")]
    public async Task 解析前はボタンを出さない()
    {
        using var h = await ShellHarness.CreateAsync(withWindow: true);
        await h.RegisterProjectAsync();
        h.Shell.IsGraftPanelOpen = true;
        await SettleAsync(h);
        var panel = Find<GraftPanel>(h.Window!);

        panel.GetVisualDescendants().OfType<Button>()
            .Where(b => AutomationProperties.GetName(b) is "適用を実行" or "解析結果を破棄" or "適用できるかを再チェック"
                or "現在の解析結果をパッチキューへ追加" or "失敗ブロックの修正依頼文をコピー")
            .Should().HaveCount(5).And.OnlyContain(b => !b.IsVisible);
        h.Shell.Graft.DiscardCommand.CanExecute(null).Should().BeFalse();
    }

    [AvaloniaFact(DisplayName = "F10・F26: 適用の結果はパネルに残り、取り消すと通知と一緒に消える")]
    public async Task 適用結果の表示()
    {
        using var h = await CreateAsync(1280, 800, right: false, ShellHarness.BuildPatch("a.py", "    gone = 2", "    kept = 3"));
        var g = h.Shell.Graft;

        await ShellHarness.ExecuteAsync(g.ApplyCommand);
        await SettleAsync(h);
        g.AppliedSummaryText.Should().Be("1件を適用しました（r1）");
        var banner = Find<GraftPanel>(h.Window!).GetVisualDescendants().OfType<Border>().Single(b => b.Name == "AppliedSummaryBanner");
        banner.IsEffectivelyVisible.Should().BeTrue();
        h.Shell.ShowAppliedRevisionCommand.CanExecute(null).Should().BeTrue();

        // 履歴の画面からの取り消し（ステータスバーの「元に戻す」を通らない経路）。
        await g.History.UndoLatestAsync();
        await SettleAsync(h);

        g.HasApplyUndoNotice.Should().BeFalse("取り消した適用の「適用しました」を残さない");
        g.HasAppliedSummary.Should().BeFalse();
    }

    [AvaloniaFact(DisplayName = "F26: 次の解析で適用の結果の表示は消える")]
    public async Task 次の解析で消える()
    {
        using var h = await CreateAsync(1280, 800, right: false, ShellHarness.BuildPatch("a.py", "    gone = 2", "    kept = 3"));
        await ShellHarness.ExecuteAsync(h.Shell.Graft.ApplyCommand);
        h.Shell.Graft.HasAppliedSummary.Should().BeTrue();

        await h.ParseAsync("a.py", "    a = 1", "    a = 2");

        h.Shell.Graft.HasAppliedSummary.Should().BeFalse();
    }

    [AvaloniaFact(DisplayName = "F20: ファイルが無いときは、差分側も一覧と同じ対処文を出し、パス違いを先に挙げる")]
    public async Task ファイルなしの対処文()
    {
        using var h = await CreateAsync(1280, 800, right: false, ShellHarness.BuildPatch("missing.py", "x", "y"));
        var remedy = ErrorCatalog.RemedyOf(ErrorCode.E210);

        remedy.Should().StartWith("まずパッチのパス");
        h.Shell.Graft.Blocks.Single().IssueLines[0].Should().Contain(remedy);
        h.Shell.Graft.Diff.MissingFileRemedyText.Should().Be($"対処: {remedy}");
    }

    [AvaloniaFact(DisplayName = "F30・F33: 修正依頼のボタンはコピーだと分かる名前で、説明は今ある設定のタブ名を指す")]
    public async Task 文言()
    {
        using var h = await CreateAsync(1280, 800, right: false, Mismatch);
        var recovery = Find<Button>(Find<GraftPanel>(h.Window!),
            b => AutomationProperties.GetName(b) == "失敗ブロックの修正依頼文をコピー");
        recovery.Content.Should().Be("修正依頼文をコピー");

        var check = Find<DiffView>(h.Window!).GetVisualDescendants().OfType<CheckBox>().First();
        (HelpTip.GetDetailed(check) ?? string.Empty).Should().Contain("適用の制限").And.NotContain("マッチング」タブ");
    }
}
