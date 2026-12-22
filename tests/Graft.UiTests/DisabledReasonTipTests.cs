using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Graft.UiTests.TestSupport;
using Graft.Views;

namespace Graft.UiTests;

/// <summary>
/// C8: 押せないボタンに理由が出ない不具合の回帰テスト。無効でもツールチップが出て、
/// 無効のときだけ理由が先頭の1行に入る。
/// </summary>
public class DisabledReasonTipTests
{
    // 説明の詳しさはアプリ全体の静的な状態なので、ほかのテストが残した値に頼らない。
    private static void UseStandardTips() => HelpTip.SetLevel(TooltipDetailLevel.Standard);

    private static string TipText(Control c)
        => (ToolTip.GetTip(c) as TextBlock)?.Text ?? string.Empty;

    private static List<Button> Buttons(ShellHarness h, string automationName)
        => h.Window!.GetVisualDescendants().OfType<Button>()
            .Where(b => AutomationProperties.GetName(b) == automationName).ToList();

    [AvaloniaFact(DisplayName = "プロジェクト未選択では、適用・ファイル・プロンプトのボタンは「プロジェクトを選ぶと使えます」と理由を出す")]
    public async Task プロジェクト未選択の理由()
    {
        using var h = await ShellHarness.CreateAsync(withWindow: true).ConfigureAwait(true);
        UseStandardTips();
        var names = new[] { "適用を実行", "AIに渡すファイルを選ぶ", "既定の依頼文をコピー", "依頼文のテンプレートを選んでコピー" };

        // バインディングの反映は低い優先度で遅れるため、ツールチップが揃うまで待つ。
        // 以前は「適用を実行」だけを待っていたが、検証するのは4つのボタンすべてなので、
        // 待つ対象も4つすべてにする（待った1つが揃った時点で残りが反映途中の窓を作らない）。
        await ShellHarness.WaitUntilAsync(() => names.All(name =>
            Buttons(h, name).Count > 0
            && Buttons(h, name).All(b => TipText(b).StartsWith("プロジェクトを選ぶと使えます")))).ConfigureAwait(true);

        foreach (var name in names)
        {
            foreach (var b in Buttons(h, name))
            {
                b.IsEffectivelyEnabled.Should().BeFalse($"{name}は押せない状態のはず");
                ToolTip.GetShowOnDisabled(b).Should().BeTrue("無効でもツールチップを出す");
                TipText(b).Should().StartWith("プロジェクトを選ぶと使えます", name);
            }
        }
    }

    [AvaloniaFact(DisplayName = "プロジェクトを選んだが未解析のとき、適用・プレビュー・破棄・キューへ追加は「先に解析してください」を先頭に出す")]
    public async Task 未解析の理由()
    {
        using var h = await ShellHarness.CreateAsync(withWindow: true).ConfigureAwait(true);
        UseStandardTips();
        await h.RegisterProjectAsync().ConfigureAwait(true);
        Dispatcher.UIThread.RunJobs();
        // 上のテストと同じ理由で、4つのボタンの文言が「先に解析してください」で揃うまで待つ。
        await ShellHarness.WaitUntilAsync(() => new[] { "適用を実行", "適用できるかを再チェック", "解析結果を破棄", "現在の解析結果をパッチキューへ追加" }
            .All(n => Buttons(h, n).Count > 0 && Buttons(h, n).All(b => TipText(b).StartsWith("先に解析してください")))).ConfigureAwait(true);

        foreach (var name in new[] { "適用を実行", "適用できるかを再チェック", "解析結果を破棄", "現在の解析結果をパッチキューへ追加" })
        {
            var buttons = Buttons(h, name);
            buttons.Should().NotBeEmpty(name);
            foreach (var b in buttons)
            {
                // 未解析の間、結果への操作ボタンは出さない（理由の文言は、キー操作などで無効になる場面のために保つ）。
                b.IsVisible.Should().BeFalse(name);
                b.Command!.CanExecute(b.CommandParameter).Should().BeFalse(name);
                TipText(b).Should().StartWith("先に解析してください", name);
            }
        }
        foreach (var b in Buttons(h, "失敗ブロックの修正依頼文をコピー"))
        {
            TipText(b).Should().StartWith("適用できなかったブロックがあるとき");
        }
    }

    [AvaloniaFact(DisplayName = "適用済みのパッチを貼り直すと、見えている「適用」が無効になり、理由を出す")]
    public async Task 適用済みは見えているボタンに理由が出る()
    {
        using var h = await ShellHarness.CreateAsync(withWindow: true).ConfigureAwait(true);
        UseStandardTips();
        await File.WriteAllTextAsync(h.ProjectPath("a.txt"), "1行目\n2行目\n").ConfigureAwait(true);
        await h.RegisterProjectAsync().ConfigureAwait(true);
        await h.ParseAsync("a.txt", "2行目", "2行目（変更後）").ConfigureAwait(true);
        await ShellHarness.ExecuteAsync(h.Shell.Graft.ApplyCommand).ConfigureAwait(true);
        await h.ParseAsync("a.txt", "2行目", "2行目（変更後）").ConfigureAwait(true);
        await ShellHarness.WaitUntilAsync(() => Buttons(h, "適用を実行").Count > 0
            && Buttons(h, "適用を実行").All(b => TipText(b).StartsWith("r1 で適用済み"))).ConfigureAwait(true);

        foreach (var b in Buttons(h, "適用を実行"))
        {
            b.IsVisible.Should().BeTrue();
            b.IsEffectivelyEnabled.Should().BeFalse();
            ToolTip.GetShowOnDisabled(b).Should().BeTrue();
            TipText(b).Should().StartWith("r1 で適用済みのパッチです");
        }
    }

    [AvaloniaFact(DisplayName = "押せるようになったら理由は消え、通常の説明だけになる")]
    public async Task 有効なら理由は出ない()
    {
        using var h = await ShellHarness.CreateAsync(withWindow: true).ConfigureAwait(true);
        UseStandardTips();
        await File.WriteAllTextAsync(h.ProjectPath("a.txt"), "1行目\n2行目\n").ConfigureAwait(true);
        await h.RegisterProjectAsync().ConfigureAwait(true);
        await h.ParseAsync("a.txt", "2行目", "2行目（変更後）").ConfigureAwait(true);
        Dispatcher.UIThread.RunJobs();
        // ツールチップの文言はバインディング経由で低い優先度で反映されるため、RunJobs()1回では
        // 空のまま検証に進むことがある（全件実行で「Did not expect TipText(b) to be empty」と
        // 落ちた）。検証する状態（文言が入り、理由が消えている）になるまで待つ。
        await ShellHarness.WaitUntilAsync(() => Buttons(h, "適用を実行").Count > 0
            && Buttons(h, "適用を実行").All(b => TipText(b).Length > 0
                && !TipText(b).Contains("先に解析してください") && !TipText(b).Contains("プロジェクトを選ぶと"))).ConfigureAwait(true);

        foreach (var b in Buttons(h, "適用を実行"))
        {
            b.IsEffectivelyEnabled.Should().BeTrue();
            TipText(b).Should().NotContain("先に解析してください").And.NotContain("プロジェクトを選ぶと");
            TipText(b).Should().NotBeEmpty();
        }
    }
}
