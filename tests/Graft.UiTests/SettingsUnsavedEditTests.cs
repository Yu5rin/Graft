using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using FluentAssertions;
using Graft.Core.PromptFocus;
using Graft.Features;
using Graft.Infra;
using Graft.Platform;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;
using Graft.Views.SettingsPanels;
using Xunit;

namespace Graft.UiTests;

/// <summary>
/// 設定画面の「保存していない編集」の回帰テスト（1.3.8）。以前は、テンプレート・観点・適用後のコマンド・
/// settings.json の直接編集を打ったまま画面を閉じると、確認も無く失われていた。
/// 画面を実際に開いて欄へ打ち、閉じたあと<b>新しい ViewModel で読み直して</b>確かめる。
/// </summary>
public class SettingsUnsavedEditTests : IDisposable
{
    private const string TemplateTab = "依頼文のテンプレート設定タブ";
    private const string FocusTab = "依頼の観点設定タブ";
    private const string HookTab = "適用後に実行するコマンド設定タブ";
    private const string JsonTab = "詳細設定タブ";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "graft-settingsunsaved", Guid.NewGuid().ToString("N"));

    private readonly ShownWindowTracker _windows = new();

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

    // ---- 依頼文のテンプレート ----

    [AvaloniaTheory(DisplayName = "テンプレートの欄に打ってフォーカスを残したまま閉じても、開き直すと残っている")]
    [InlineData("escape")]
    [InlineData("x")]
    [InlineData("button")]
    public async Task テンプレートは閉じても残る(string how)
    {
        var h = await HarnessAsync();
        await SeedTemplateAsync(h.Paths);
        var window = await OpenAsync(h, TemplateTab);
        h.Vm.Templates.SelectedTemplate = h.Vm.Templates.Templates.Single(t => t.Id == "custom-a");
        await SettleAsync();

        var body = Box(window, "テンプレート本文");
        body.Focus();
        body.Text = "打ちかけの本文";

        await CloseAsync(window, how);

        h.Dialogs.ThreeWayCount.Should().Be(0, "テンプレートは自動保存なので確認しない");
        var reloaded = await new PromptTemplateStore(h.Paths).LoadAsync();
        reloaded.Value.Single(t => t.Id == "custom-a").Body.Should().Be("打ちかけの本文");
    }

    [AvaloniaFact(DisplayName = "テンプレートは、欄を離れたとき・別の項目へ移ったときに保存される")]
    public async Task テンプレートは欄を離れると保存される()
    {
        var h = await HarnessAsync();
        await SeedTemplateAsync(h.Paths);
        var window = await OpenAsync(h, TemplateTab);
        var custom = h.Vm.Templates.Templates.Single(t => t.Id == "custom-a");
        h.Vm.Templates.SelectedTemplate = custom;
        await SettleAsync();

        var body = Box(window, "テンプレート本文");
        body.Focus();
        body.Text = "一度目";
        Box(window, "テンプレート名").Focus();
        await WaitForAsync(async () => await TemplateBodyAsync(h.Paths) == "一度目");

        custom.Body = "二度目";
        h.Vm.Templates.SelectedTemplate = h.Vm.Templates.Templates.First();
        await WaitForAsync(async () => await TemplateBodyAsync(h.Paths) == "二度目");
    }

    [AvaloniaFact(DisplayName = "テンプレートを続けて保存しても、古い内容で上書きしない")]
    public async Task テンプレートの保存が重なっても新しい内容が残る()
    {
        var h = await HarnessAsync();
        await SeedTemplateAsync(h.Paths);
        await h.Vm.InitializeAsync();
        var entry = h.Vm.Templates.Templates.Single(t => t.Id == "custom-a");

        var tasks = new List<Task>();
        for (var i = 0; i < 20; i++)
        {
            entry.Body = $"版{i}";
            tasks.Add(h.Vm.Templates.CommitAsync(entry));
        }
        await Task.WhenAll(tasks);

        (await TemplateBodyAsync(h.Paths)).Should().Be("版19");
        entry.IsDirty.Should().BeFalse();
    }

    [AvaloniaFact(DisplayName = "テンプレートを書き込めないときは理由を出し、閉じるときに確認する")]
    public async Task テンプレートの書き込み失敗が見える()
    {
        var h = await HarnessAsync();
        await SeedTemplateAsync(h.Paths);
        var window = await OpenAsync(h, TemplateTab);
        var entry = h.Vm.Templates.Templates.Single(t => t.Id == "custom-a");
        h.Vm.Templates.SelectedTemplate = entry;
        await SettleAsync();

        // 保存先を同じ名前のフォルダに置き換えて、書き込みを失敗させる。
        File.Delete(h.Paths.TemplatesFilePath);
        Directory.CreateDirectory(h.Paths.TemplatesFilePath);
        entry.Body = "書けない本文";

        (await h.Vm.Templates.CommitAsync(entry)).Should().BeFalse();
        entry.Problem.Should().Contain("保存されていません");
        entry.Body.Should().Be("書けない本文", "入力は消さない");

        h.Dialogs.Answers.Enqueue(null);
        window.Close();
        await WaitForAsync(() => h.Dialogs.ThreeWayCount == 1);
        await SettleAsync();
        window.IsVisible.Should().BeTrue("キャンセルなら閉じない");
    }

    [AvaloniaFact(DisplayName = "組み込みのテンプレートは理由が画面に出て、「複製」で自分用にできる")]
    public async Task 組み込みテンプレートは複製できる()
    {
        var h = await HarnessAsync();
        var window = await OpenAsync(h, TemplateTab);
        h.Vm.Templates.SelectedTemplate = h.Vm.Templates.Templates.First(t => t.IsBuiltIn);
        await SettleAsync();

        window.GetVisualDescendants().OfType<TextBlock>()
            .Should().Contain(t => t.IsEffectivelyVisible && t.Text != null && t.Text.Contains("組み込みのテンプレートは編集できません"));

        var duplicate = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "複製"));
        duplicate.Command!.Execute(null);
        await WaitForAsync(() => h.Vm.Templates.SelectedTemplate is { IsBuiltIn: false });

        var reloaded = await new PromptTemplateStore(h.Paths).LoadAsync();
        reloaded.Value.Should().ContainSingle(t => !t.IsBuiltIn && t.Name.EndsWith("（複製）"));
    }

    // ---- 依頼の観点 ----

    [AvaloniaFact(DisplayName = "観点の指示文を打って閉じても残る。打っている間は見出しを差し込まない")]
    public async Task 観点は閉じても残る()
    {
        var h = await HarnessAsync();
        await SeedFocusAsync(h.Paths);
        var window = await OpenAsync(h, FocusTab);
        h.Vm.Focuses.SelectedFocus = h.Vm.Focuses.Focuses.Single(f => f.Id == "custom-f");
        await SettleAsync();

        var body = Box(window, "観点の指示文");
        body.Focus();
        body.Text = "- 見出しの無い指示";
        body.CaretIndex = 3;

        // 欄を離れて保存しても、編集欄の文字とカーソルは書き換えない。
        Box(window, "観点の名前").Focus();
        await WaitForAsync(async () => await FocusBodyAsync(h.Paths) == "## 夜の観点\n- 見出しの無い指示");
        body.Text.Should().Be("- 見出しの無い指示");
        body.CaretIndex.Should().Be(3);

        body.Focus();
        body.Text = "- 閉じる直前の指示";
        await CloseAsync(window, "escape");

        h.Dialogs.ThreeWayCount.Should().Be(0);
        (await FocusBodyAsync(h.Paths)).Should().Be("## 夜の観点\n- 閉じる直前の指示");
    }

    [AvaloniaTheory(DisplayName = "不正な観点（名前が空・VBA専用でないのに見出しVBA）は保存せず、閉じるときに3択で確認する")]
    [InlineData("cancel")]
    [InlineData("discard")]
    [InlineData("save")]
    public async Task 不正な観点の確認(string answer)
    {
        var h = await HarnessAsync();
        await SeedFocusAsync(h.Paths);
        var window = await OpenAsync(h, FocusTab);
        var entry = h.Vm.Focuses.Focuses.Single(f => f.Id == "custom-f");
        h.Vm.Focuses.SelectedFocus = entry;
        await SettleAsync();

        var name = Box(window, "観点の名前");
        name.Focus();
        name.Text = "";
        Box(window, "観点のツールチップ").Focus();
        await WaitForAsync(() => entry.Problem is not null);
        entry.Problem.Should().Contain("名前を入力");
        name.Text.Should().BeEmpty("入力は消さない");

        h.Dialogs.Answers.Enqueue(answer switch { "cancel" => null, "discard" => false, _ => true });
        window.Close();
        await WaitForAsync(() => h.Dialogs.ThreeWayCount == 1);
        await SettleAsync();

        window.IsVisible.Should().Be(answer != "discard", "保存を選んでも不正なままなら閉じない");
        (await new PromptFocusStore(h.Paths).LoadAsync()).Value.Single(f => f.Id == "custom-f").Name.Should().Be("夜の観点");
        if (answer == "discard") entry.Name.Should().Be("夜の観点", "捨てた入力は次に開いたとき残らない");
        else entry.Name.Should().BeEmpty();
    }

    [AvaloniaFact(DisplayName = "見出し「VBA」を VBA 専用でない観点に選ぶと保存せず、チェックを入れると保存する")]
    public async Task 見出しVBAの検証()
    {
        var h = await HarnessAsync();
        await SeedFocusAsync(h.Paths);
        await h.Vm.InitializeAsync();
        var entry = h.Vm.Focuses.Focuses.Single(f => f.Id == "custom-f");
        h.Vm.Focuses.SelectedFocus = entry;

        entry.Group = PromptFocusGroups.Vba;
        await WaitForAsync(() => entry.Problem is not null);
        entry.VbaOnly = true;
        await WaitForAsync(async () => (await new PromptFocusStore(h.Paths).LoadAsync()).Value
            .Single(f => f.Id == "custom-f").Group == PromptFocusGroups.Vba);
        entry.Problem.Should().BeNull();
    }

    // ---- 適用後に実行するコマンド ----

    [AvaloniaTheory(DisplayName = "コマンドを打って閉じると3択で確認する（自動では保存しない）")]
    [InlineData("cancel")]
    [InlineData("discard")]
    [InlineData("save")]
    public async Task コマンドは閉じるときに確認する(string answer)
    {
        var h = await HarnessAsync(projects: 1);
        var window = await OpenAsync(h, HookTab);

        var command = Box(window, "実行コマンド");
        command.Focus();
        command.Text = "echo changed";
        await SettleAsync();
        (await HookCommandAsync(h.Paths, "p0")).Should().Be("echo p0", "打ちかけは自動保存しない");

        h.Dialogs.Answers.Enqueue(answer switch { "cancel" => null, "discard" => false, _ => true });
        window.Close();
        await WaitForAsync(() => h.Dialogs.ThreeWayCount == 1);
        await SettleAsync();

        window.IsVisible.Should().Be(answer == "cancel");
        (await HookCommandAsync(h.Paths, "p0")).Should().Be(answer == "save" ? "echo changed" : "echo p0");

        if (answer == "discard")
        {
            var reopened = await OpenAsync(h, HookTab);
            Box(reopened, "実行コマンド").Text.Should().Be("echo p0", "次に開いたときは保存済みの内容");
        }
    }

    [AvaloniaTheory(DisplayName = "未保存のまま対象プロジェクトを切り替えると3択で確認する")]
    [InlineData("cancel")]
    [InlineData("discard")]
    [InlineData("save")]
    public async Task コマンドは切り替えるときに確認する(string answer)
    {
        var h = await HarnessAsync(projects: 2);
        var window = await OpenAsync(h, HookTab);
        var hooks = h.Vm.Hooks;
        var first = hooks.SelectedProject!.DisplayName;
        var other = hooks.Projects.Single(p => p.DisplayName != first);

        Box(window, "実行コマンド").Text = "echo changed";
        h.Dialogs.Answers.Enqueue(answer switch { "cancel" => null, "discard" => false, _ => true });
        var combo = window.GetVisualDescendants().OfType<ComboBox>()
            .Single(c => AutomationProperties.GetName(c) == "コマンドの対象プロジェクト");
        combo.SelectedItem = other;
        await WaitForAsync(() => h.Dialogs.ThreeWayCount == 1);
        await SettleAsync();

        var expectedProject = answer == "cancel" ? first : other.DisplayName;
        hooks.SelectedProject!.DisplayName.Should().Be(expectedProject);
        ((Project)combo.SelectedItem!).DisplayName.Should().Be(expectedProject);
        Box(window, "実行コマンド").Text.Should().Be(answer == "cancel" ? "echo changed" : $"echo {expectedProject}");
        (await HookCommandAsync(h.Paths, first)).Should().Be(answer == "save" ? "echo changed" : $"echo {first}");
    }

    [AvaloniaFact(DisplayName = "コマンドを削除しても、ほかのコマンドの打ちかけは保存しない")]
    public async Task 削除は打ちかけを保存しない()
    {
        var h = await HarnessAsync(projects: 1);
        await new ProjectStore(h.Paths).UpdateAsync(
            (await new ProjectStore(h.Paths).LoadAsync()).Value[0].Id,
            p => p with
            {
                PostApplyHooks = p.PostApplyHooks.Append(new PostApplyHook { Name = "2件目", Command = "echo second" }).ToList(),
            });
        await h.Vm.InitializeAsync();

        h.Vm.Hooks.Hooks[0].Command = "echo half-typed";
        h.Vm.Hooks.SelectedHook = h.Vm.Hooks.Hooks[1];
        h.Vm.Hooks.DeleteCommand.Execute(null);
        await WaitForAsync(() => !h.Vm.Hooks.DeleteCommand.IsExecuting);

        var saved = (await new ProjectStore(h.Paths).LoadAsync()).Value[0].PostApplyHooks;
        saved.Should().ContainSingle().Which.Command.Should().Be("echo p0");
        h.Vm.Hooks.Hooks[0].Command.Should().Be("echo half-typed");
    }

    [AvaloniaFact(DisplayName = "コマンドが0件のとき、追加ボタンは1つで、空の案内は区切りをまたがない")]
    public async Task 空の状態()
    {
        var h = await HarnessAsync(projects: 1, withHooks: false);
        var window = await OpenAsync(h, HookTab);
        var view = window.GetVisualDescendants().OfType<HookSettingsView>().Single();

        view.GetVisualDescendants().OfType<Button>()
            .Count(b => b.IsEffectivelyVisible && Equals(b.Content, "コマンドを追加")).Should().Be(1);
        view.GetVisualDescendants().OfType<ListBox>().Should().NotContain(l => l.IsEffectivelyVisible);
        view.GetVisualDescendants().OfType<GridSplitter>().Should().NotContain(l => l.IsEffectivelyVisible);
    }

    // ---- settings.json の直接編集 ----

    [AvaloniaTheory(DisplayName = "settings.json を書き換えて閉じると3択で確認する")]
    [InlineData("cancel")]
    [InlineData("discard")]
    [InlineData("save")]
    [InlineData("save-invalid")]
    public async Task JSONは閉じるときに確認する(string answer)
    {
        var h = await HarnessAsync();
        var window = await OpenAsync(h, JsonTab);
        var box = Box(window, "settings.jsonの内容");
        var original = box.Text!;
        box.Focus();
        box.Text = answer == "save-invalid" ? "{ こわれた" : original.Replace("\"requireSummary\": true", "\"requireSummary\": false");
        box.Text.Should().NotBe(original);

        h.Dialogs.Answers.Enqueue(answer switch { "cancel" => null, "discard" => false, _ => true });
        window.Close();
        await WaitForAsync(() => h.Dialogs.ThreeWayCount == 1);
        await SettleAsync();

        window.IsVisible.Should().Be(answer is "cancel" or "save-invalid");
        var saved = (await new SettingsStore(h.Paths).LoadAsync()).Value;
        saved.RequireSummary.Should().Be(answer != "save");
        if (answer == "save-invalid") h.Vm.JsonParseError.Should().NotBeNull();
        if (answer == "discard") h.Vm.JsonText.Should().Be(original);
    }

    [AvaloniaFact(DisplayName = "他のタブの自動保存で、settings.json の打ちかけが消えない")]
    public async Task 自動保存はJSONの打ちかけを消さない()
    {
        var h = await HarnessAsync();
        await h.Vm.InitializeAsync();
        h.Vm.JsonText = "打ちかけ";

        h.Vm.RequireSummary = false;
        await h.Vm.FlushPendingSaveAsync();

        h.Vm.JsonText.Should().Be("打ちかけ");
    }

    // ---- プロジェクトの選択欄 ----

    [AvaloniaTheory(DisplayName = "プロジェクトが0件なら、選択欄に「プロジェクトがありません」と出る")]
    [InlineData(TemplateTab)]
    [InlineData(HookTab)]
    [InlineData("統計タブ")]
    public async Task プロジェクトが無いときの案内(string tab)
    {
        var h = await HarnessAsync();
        var window = await OpenAsync(h, tab);
        window.GetVisualDescendants().OfType<TextBlock>()
            .Should().Contain(t => t.IsEffectivelyVisible && t.Text == "プロジェクトがありません");
    }

    [AvaloniaFact(DisplayName = "各タブを見ただけで閉じると、確認は出ない")]
    public async Task 見ただけなら確認しない()
    {
        var h = await HarnessAsync(projects: 2);
        await SeedFocusAsync(h.Paths);
        await SeedTemplateAsync(h.Paths);
        var window = await OpenAsync(h, TemplateTab);
        foreach (var tab in new[] { FocusTab, HookTab, "統計タブ", JsonTab })
        {
            window.GetLogicalDescendants().OfType<TabItem>()
                .Single(t => AutomationProperties.GetName(t) == tab).IsSelected = true;
            await SettleAsync();
        }
        h.Vm.Focuses.SelectedFocus = h.Vm.Focuses.Focuses.Last();
        await SettleAsync();
        h.Vm.Focuses.SelectedFocus = h.Vm.Focuses.Focuses.First();
        await SettleAsync();

        await CloseAsync(window, "escape");

        h.Dialogs.ThreeWayCount.Should().Be(0);
    }

    // ---- 最小の窓 ----

    [AvaloniaFact(DisplayName = "800x600 で、テンプレートの説明・一覧・ボタンが重ならない")]
    public async Task 最小の窓で重ならない()
    {
        var h = await HarnessAsync(projects: 1);
        var window = await OpenAsync(h, TemplateTab);
        window.Width = 800;
        window.Height = 600;
        await SettleAsync();

        var view = window.GetVisualDescendants().OfType<TemplateSettingsView>().Single();
        Rect Bounds(Visual v) => new(v.TranslatePoint(default, view)!.Value, v.Bounds.Size);
        var list = view.GetVisualDescendants().OfType<ListBox>().Single(l => AutomationProperties.GetName(l) == "テンプレート一覧");
        var hint = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text != null && t.Text.StartsWith("一覧の右の数字は"));
        var add = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "テンプレートを追加"));

        Bounds(list).Top.Should().BeGreaterThanOrEqualTo(Bounds(hint).Bottom);
        Bounds(add).Top.Should().BeGreaterThanOrEqualTo(Bounds(list).Bottom);
    }

    [AvaloniaFact(DisplayName = "800x600 で、観点の見出しの選択欄が右で切れない")]
    public async Task 最小の窓で見出しが切れない()
    {
        var h = await HarnessAsync();
        var window = await OpenAsync(h, FocusTab);
        window.Width = 800;
        window.Height = 600;
        await SettleAsync();

        var combo = window.GetVisualDescendants().OfType<ComboBox>()
            .Single(c => AutomationProperties.GetName(c) == "観点の見出し");
        var scroll = combo.GetVisualAncestors().OfType<ScrollViewer>().First();
        (combo.TranslatePoint(default, scroll)!.Value.X + combo.Bounds.Width)
            .Should().BeLessThanOrEqualTo(scroll.Bounds.Width + 0.5);
    }

    // ---- 道具 ----

    private sealed record Harness(AppPaths Paths, SettingsViewModel Vm, ScriptedDialogs Dialogs);

    private async Task<Harness> HarnessAsync(int projects = 0, bool withHooks = true)
    {
        var paths = new AppPaths(Path.Combine(_root, Guid.NewGuid().ToString("N")));
        paths.EnsureCoreDirectoriesExist();
        var store = new ProjectStore(paths);
        for (var i = 0; i < projects; i++)
        {
            var name = $"p{i}";
            var directory = Path.Combine(_root, "projects", Guid.NewGuid().ToString("N"), name);
            Directory.CreateDirectory(directory);
            var registered = await store.RegisterAsync(directory, name);
            if (withHooks)
            {
                await store.UpdateAsync(registered.Value.Id, p => p with
                {
                    PostApplyHooks = new[] { new PostApplyHook { Name = name, Command = $"echo {name}" } },
                });
            }
        }

        var dialogs = new ScriptedDialogs();
        return new Harness(paths, new SettingsViewModel(paths, dialogs, new AvaloniaUiServices()), dialogs);
    }

    private async Task<SettingsWindow> OpenAsync(Harness h, string tab)
    {
        var window = _windows.Track(new SettingsWindow(h.Vm));
        window.Show();
        await SettleAsync();
        window.GetLogicalDescendants().OfType<TabItem>()
            .Single(t => AutomationProperties.GetName(t) == tab).IsSelected = true;
        await SettleAsync();
        return window;
    }

    private static async Task CloseAsync(SettingsWindow window, string how)
    {
        var closed = false;
        window.Closed += (_, _) => closed = true;
        switch (how)
        {
            case "escape":
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                break;
            case "x":
                window.Close();
                break;
            default:
                var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "閉じる"));
                button.Focus();
                window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                break;
        }
        await WaitForAsync(() => closed);
    }

    private static TextBox Box(Window window, string name)
        => window.GetVisualDescendants().OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == name);

    private static Task SeedTemplateAsync(AppPaths paths)
        => new PromptTemplateStore(paths).SaveAsync(new[] { new PromptTemplate { Id = "custom-a", Name = "自分用", Body = "元の本文" } });

    private static async Task SeedFocusAsync(AppPaths paths)
        => await new PromptFocusStore(paths).SaveAsync(new[]
        {
            new PromptFocus { Id = "custom-f", Group = PromptFocusGroups.Mine, Name = "夜の観点", Body = "## 夜の観点" },
        });

    private static async Task<string> TemplateBodyAsync(AppPaths paths)
        => (await new PromptTemplateStore(paths).LoadAsync()).Value.Single(t => t.Id == "custom-a").Body;

    private static async Task<string> FocusBodyAsync(AppPaths paths)
        => (await new PromptFocusStore(paths).LoadAsync()).Value.Single(f => f.Id == "custom-f").Body;

    private static async Task<string> HookCommandAsync(AppPaths paths, string project)
        => (await new ProjectStore(paths).LoadAsync()).Value.Single(p => p.DisplayName == project).PostApplyHooks[0].Command;

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        condition().Should().BeTrue("待っていた状態にならなかった");
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await condition()) return;
            await Task.Delay(10);
        }
        (await condition()).Should().BeTrue("待っていた状態にならなかった");
    }

    private static async Task SettleAsync()
    {
        for (var i = 0; i < 20; i++) await Task.Delay(10);
    }

    private sealed class ScriptedDialogs : IDialogService
    {
        public Queue<bool?> Answers { get; } = new();

        public int ThreeWayCount { get; private set; }

        public Task<bool?> ConfirmThreeWayAsync(string title, string message, string yesLabel, string noLabel)
        {
            ThreeWayCount++;
            return Task.FromResult(Answers.Count > 0 ? Answers.Dequeue() : null);
        }

        public Task<bool> ConfirmAsync(string title, string message, string actionLabel) => Task.FromResult(true);

        public Task<string?> PromptAsync(string title, string message, string? initial = null) => Task.FromResult(initial);

        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<string?> PickFileAsync(string title, IReadOnlyList<string>? extensions = null) => Task.FromResult<string?>(null);

        public Task<string?> SaveFileAsync(string title, string suggestedFileName, IReadOnlyList<string>? extensions = null) => Task.FromResult<string?>(null);

        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
    }
}
