using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Graft.Core;
using Graft.Features;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;

namespace Graft.UiTests;

/// <summary>
/// 全画面の批評（起動直後・初回の道筋・履歴の操作・依頼文のドロップダウン・重複する入口）の回帰テスト。
/// 文字幅に依存しないよう、座標は「親の中に収まるか」だけを見る。
/// </summary>
public class CritiqueEntryPointTests
{
    private static List<Button> VisibleButtons(Visual root)
        => root.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();

    [AvaloniaFact(DisplayName = "F8: プロジェクトが無いと中央は登録の主ボタン1つで、選択欄に「プロジェクトを選ぶ」が出る")]
    public async Task 未登録の起動直後は登録へ誘導する()
    {
        using var h = await ShellHarness.CreateAsync(withWindow: true).ConfigureAwait(true);
        var window = h.Window!;
        Dispatcher.UIThread.RunJobs();
        var editor = window.GetVisualDescendants().OfType<EditorPane>().Single();

        VisibleButtons(editor).Should().ContainSingle(b => Equals(b.Content, "フォルダを追加"))
            .Which.Classes.Should().Contain("primary");
        VisibleButtons(editor).Should().NotContain(b => Equals(b.Content, "ファイルを探す（Ctrl+P）"));
        window.GetControl<TextBlock>("ProjectPlaceholderText").IsVisible.Should().BeTrue();

        await h.RegisterProjectAsync().ConfigureAwait(true);
        Dispatcher.UIThread.RunJobs();

        VisibleButtons(editor).Should().ContainSingle(b => Equals(b.Content, "ファイルを探す（Ctrl+P）"));
        VisibleButtons(editor).Should().NotContain(b => Equals(b.Content, "フォルダを追加"));
        window.GetControl<TextBlock>("ProjectPlaceholderText").IsVisible.Should().BeFalse();
    }

    [AvaloniaFact(DisplayName = "F18・F40・F41・F42: 履歴の操作は文字つき、種別なしの札は出ず、差分の案内は折り返し、重ねた×は無い")]
    public async Task 履歴まわりの表示()
    {
        using var h = await ShellHarness.CreateAsync(withWindow: true).ConfigureAwait(true);
        var window = h.Window!;
        await File.WriteAllTextAsync(h.ProjectPath("a.txt"), "before\n").ConfigureAwait(true);
        await h.RegisterProjectAsync().ConfigureAwait(true);
        await h.ParseAsync("a.txt", "before", "after").ConfigureAwait(true);
        await ShellHarness.ExecuteAsync(h.Shell.Graft.ApplyCommand).ConfigureAwait(true);

        h.Shell.ShowSideView(SideViewKind.History);
        await ShellHarness.WaitUntilAsync(() => h.Shell.Graft.History.Items.Count > 0).ConfigureAwait(true);
        var row = h.Shell.Graft.History.Items[0];
        h.Shell.Graft.History.SelectedItem = row;
        await ShellHarness.WaitUntilAsync(() => h.Shell.Graft.HistoryDiff.HasFiles).ConfigureAwait(true);
        window.Width = 960;
        window.Height = 600;
        Dispatcher.UIThread.RunJobs();

        row.HasType.Should().BeFalse();
        row.AutomationName.Should().NotContain("、-、");

        var pane = window.GetVisualDescendants().OfType<HistoryPane>().Single();
        var texts = pane.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        texts.Should().Contain("この適用を取り消す").And.Contain("ここまで戻す").And.NotContain("-");

        var banner = window.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Name == "BannerTextBlock" && t.IsEffectivelyVisible);
        var view = window.GetVisualDescendants().OfType<HistoryDiffView>().Single(v => v.IsEffectivelyVisible);
        var right = banner.TranslatePoint(new Point(banner.Bounds.Width, 0), view)!.Value.X;
        right.Should().BeLessThanOrEqualTo(view.Bounds.Width, "案内文は差分の幅の中で折り返す");

        var editor = window.GetVisualDescendants().OfType<EditorPane>().Single();
        editor.FindControl<Button>("DiffCloseButton").Should().BeNull("閉じる×はタブの1つだけにする");
        VisibleButtons(editor).Should().Contain(
            b => Avalonia.Automation.AutomationProperties.GetName(b) == "タブを閉じる", "選択中のタブの×は常に見える");
    }

    [AvaloniaFact(DisplayName = "F29: 依頼文の一覧は形式ごとに出し、切り替えは同じ用途へ移る。テンプレートと自作分は減らない")]
    public async Task 依頼文の一覧は形式で分ける()
    {
        using var h = await ShellHarness.CreateAsync().ConfigureAwait(true);
        await new PromptTemplateStore(h.AppPaths).SaveAsync(
            PromptTemplateStore.BuiltIns.Append(new PromptTemplate { Id = "custom-a", Name = "自作", Body = "x" }).ToList())
            .ConfigureAwait(true);
        await h.RegisterProjectAsync().ConfigureAwait(true);
        var copy = h.Shell.Graft.PromptCopy!;
        copy.IsOpen = true;
        await ShellHarness.WaitUntilAsync(() => copy.VisibleTemplates.Count > 0 && copy.SelectedTemplate is not null).ConfigureAwait(true);

        string[] Ids() => copy.VisibleTemplates.Select(t => t.Template.Id).ToArray();
        Ids().Should().Equal("builtin-full", "builtin-continuation", "builtin-fix-request", "builtin-new-file", "builtin-investigate", "custom-a");

        copy.SelectedTemplate = copy.VisibleTemplates.Single(t => t.Template.Id == "builtin-fix-request");
        copy.UseGraftFormat = true;

        copy.SelectedTemplate!.Template.Id.Should().Be("builtin-graft-fix-request");
        Ids().Should().Equal("builtin-graft-full", "builtin-graft-continuation", "builtin-graft-fix-request",
            "builtin-graft-new-file", "builtin-investigate", "custom-a");
        copy.VisibleTemplates.Single(t => t.Template.Id == "builtin-graft-full").ListText.Should().NotContain("Graft独自形式");
        copy.Templates.Should().HaveCount(PromptTemplateStore.BuiltIns.Count + 1);
    }
}
