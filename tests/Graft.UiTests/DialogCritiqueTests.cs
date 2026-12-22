using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Graft.Core;
using Graft.Core.Vba;
using Graft.Features;
using Graft.Infra;
using Graft.Platform;
using Graft.Platform.Null;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;

namespace Graft.UiTests;

/// <summary>画面の批評で挙がった、窓まわりの指摘（ボタンの並び・凡例・プレビュー・キュー・説明書）の回帰テスト。</summary>
public class DialogCritiqueTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "graft-critique", Guid.NewGuid().ToString("N"));
    private readonly ShownWindowTracker _windows = new();

    public DialogCritiqueTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _windows.Dispose();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 後始末の失敗は検証結果に影響しない。
        }
        GC.SuppressFinalize(this);
    }

    [AvaloniaFact(DisplayName = "選択の確認窓: やめる側は指定の順に関わらず右端に置き、主ボタンにしない")]
    public void やめる側は右端で青くしない()
    {
        var request = new VbaChoiceRequest("確認", "本文", new[]
        {
            new VbaChoiceOption("cancel", "やめる", IsDefault: true, IsCancel: true),
            new VbaChoiceOption("run", "反映する"),
        });
        var window = _windows.Track(new VbaChoiceWindow(request));
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var buttons = window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Content is "反映する" or "やめる").ToList();
        buttons.Select(b => b.Content).Should().Equal(new object?[] { "反映する", "やめる" });
        buttons[1].IsDefault.Should().BeTrue("取り消せない操作では Enter がやめる側のまま");
        buttons[1].Classes.Should().NotContain("primary");
    }

    [AvaloniaFact(DisplayName = "衝突の窓: Excel 側を採用は青くも既定にもせず、Enter は中止。控えが残らないことを書く")]
    public void 衝突の窓は採用を既定にしない()
    {
        var item = new VbaConflictItem("Modules/Module1.bas", VbaModuleKind.Standard, "Module1", "Sub A()\r\nEnd Sub", "Sub B()\r\nEnd Sub");
        var vm = new VbaConflictViewModel(
            new VbaConflictRequest(VbaConflictScene.ManualPush, new[] { item }), new Settings(), new AvaloniaUiServices());
        var window = _windows.Track(new VbaConflictWindow(vm));
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var buttons = window.GetVisualDescendants().OfType<Button>().ToList();
        var adopt = buttons.Single(b => b.Name == "AdoptButton");
        adopt.IsDefault.Should().BeFalse();
        adopt.Classes.Should().NotContain("primary");
        buttons.Where(b => b.IsDefault && b.IsVisible).Should().ContainSingle()
            .Which.Name.Should().Be(vm.CanAbort ? "AbortButton" : "SkipButton");
        vm.GuideText.Should().Contain("控えに残してから Excel の内容で置き換えます");
    }

    [AvaloniaFact(DisplayName = "ファイルを選ぶ窓: 印の凡例があり、同じ名前の「プレビュー」ボタンは無く、タブを開くと組み立てる")]
    public async Task 凡例とプレビュータブ()
    {
        var appPaths = new AppPaths(Path.Combine(_root, "app"));
        appPaths.EnsureCoreDirectoriesExist();
        var projectDir = Path.Combine(_root, "project");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "a.py"), "print('graft-preview')\n");
        var store = new ProjectStore(appPaths);
        var registered = (await store.RegisterAsync(projectDir, "p")).Value;
        var vm = new ContextCollectViewModel(
            appPaths, store, registered, new Settings(), new AvaloniaUiServices(), new NullDialogService());
        var window = _windows.Track(new ContextCollectWindow(vm));
        window.Show();
        await WaitForAsync(() => vm.Files.Count > 0 && !vm.IsScanning);

        var legend = window.FindControl<StackPanel>("StateLegend")!;
        legend.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)
            .Should().Equal("内容も出す", "構成だけ", "出さない");
        window.GetVisualDescendants().OfType<Button>().Should().NotContain(b => Equals(b.Content, "プレビュー"));
        vm.PreviewLines.Should().BeEmpty("タブを開くまで組み立てない");

        var tabs = window.FindControl<TabControl>("MainTabs")!;
        tabs.SelectedItem = window.FindControl<TabItem>("PreviewTab");
        await WaitForAsync(() => vm.PreviewLines.Count > 0);

        // 開いたまま収集モードを変えると作り直す。
        var before = vm.PreviewLines;
        vm.SelectedMode = vm.Modes.Select(m => m.Mode).First(m => m != vm.SelectedMode);
        Dispatcher.UIThread.RunJobs();
        await WaitForAsync(() => vm.PreviewLines.Count > 0 && !ReferenceEquals(before, vm.PreviewLines));
    }

    [AvaloniaFact(DisplayName = "パッチキュー: 増減行数を出し、選んだ項目の差分を出す")]
    public void キューの行数と差分()
    {
        const string patch = """
            <<<< FILE: settings.json
            summary: 設定の変更
            <<<<<<< SEARCH
            "a": 1,
            "b": 2,
            =======
            "a": 1,
            "b": 3,
            "c": 4,
            >>>>>>> REPLACE
            >>>> END

            """;
        var parsed = new PatchParser().Parse(patch);
        parsed.IsSuccess.Should().BeTrue();
        var queue = new PatchQueue(new AppPaths(Path.Combine(_root, "queue")));
        queue.Add(parsed.Value).IsSuccess.Should().BeTrue();

        var vm = new QueueViewModel(queue, new NullDialogService());
        var window = _windows.Track(new QueueWindow(vm));
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var row = vm.Items.Single();
        row.CountText.Should().Be("+2 -1 行");
        vm.SelectedItem.Should().BeSameAs(row, "開いた直後から差分が見える");
        row.DiffLines.Where(l => l.IsAdded).Select(l => l.Text).Should().Equal("\"b\": 3,", "\"c\": 4,");
        window.FindControl<ListBox>("QueueDiffListBox")!.ItemCount.Should().Be(row.DiffLines.Count);
    }

    [AvaloniaFact(DisplayName = "取扱説明書: Ctrl+F で探して Enter で次へ、Esc は検索欄だけを閉じる。目次へ戻れる")]
    public void 説明書の検索と目次へ戻る()
    {
        var window = _windows.Track(new ManualWindow());
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        var finder = window.FindControl<FindBar>("Finder")!;
        finder.IsVisible.Should().BeTrue();
        var query = finder.FindControl<TextBox>("QueryBox")!;
        query.IsFocused.Should().BeTrue("Ctrl+F で欄にフォーカスが移る");
        query.Text = "リビジョン";
        Dispatcher.UIThread.RunJobs();

        var count = finder.FindControl<TextBlock>("CountText")!;
        count.Text.Should().StartWith("1/").And.NotBe("1/1");
        Selected(window).Should().ContainSingle();
        var first = Selected(window)[0];

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        count.Text.Should().StartWith("2/");
        closed.Should().BeFalse("検索欄の Enter で既定の「閉じる」を押さない");
        var scroll = window.FindControl<ScrollViewer>("ManualContentScroll")!;

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        finder.IsVisible.Should().BeFalse();
        closed.Should().BeFalse();
        Selected(window).Should().BeEmpty();
        first.Should().NotBeNull();

        scroll.Offset = new Avalonia.Vector(0, scroll.Extent.Height);
        Dispatcher.UIThread.RunJobs();
        var bottom = scroll.Offset.Y;
        window.FindControl<Button>("BackToTocButton")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        scroll.Offset.Y.Should().BeLessThan(bottom / 4);
    }

    [AvaloniaFact(DisplayName = "取扱説明書の目次: 番号とリンクの文字の上端がそろう")]
    public void 目次の高さがそろう()
    {
        var window = _windows.Track(new ManualWindow());
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var link = window.GetVisualDescendants().OfType<Button>()
            .First(b => AutomationProperties.GetName(b)?.StartsWith("目次: ", StringComparison.Ordinal) == true);
        var row = (Grid)link.Parent!;
        var number = row.Children.OfType<SelectableTextBlock>().Single();
        var linkText = link.GetVisualDescendants().OfType<TextBlock>().First();

        var numberTop = number.TranslatePoint(default, row)!.Value.Y;
        var linkTop = linkText.TranslatePoint(default, row)!.Value.Y;
        linkTop.Should().BeApproximately(numberTop, 0.5);
    }

    [AvaloniaFact(DisplayName = "最新のログ: Ctrl+F で探せて、最後の一致から見せる")]
    public void ログの検索()
    {
        var window = _windows.Track(new LogViewerWindow("test.log", "abc\nERROR one\nabc\nerror two\n"));
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        var finder = window.FindControl<FindBar>("Finder")!;
        finder.FindControl<TextBox>("QueryBox")!.Text = "error";
        Dispatcher.UIThread.RunJobs();

        finder.FindControl<TextBlock>("CountText")!.Text.Should().Be("2/2");
        window.FindControl<TextBox>("LogContentText")!.SelectedText.Should().Be("error");
    }

    private static List<SelectableTextBlock> Selected(Window window)
        => window.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Where(t => t.SelectionEnd != t.SelectionStart).ToList();

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
        condition().Should().BeTrue();
    }
}
