using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Graft.Infra;
using Graft.Platform;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;
using Xunit;

namespace Graft.UiTests;

/// <summary>
/// 画面の批評で挙がった設定画面の指摘（F22・F23・F24・F28・F35・F36）の回帰テスト。
/// </summary>
public sealed class SettingsCritiqueTests : IDisposable
{
    private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "GraftSettingsCritique", Guid.NewGuid().ToString("N"));
    private readonly ShownWindowTracker _windows = new();

    public void Dispose()
    {
        _windows.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    [AvaloniaFact(DisplayName = "F22: 新規ファイルの文字コードは選択式で、選んだ値が保存される")]
    public async Task 文字コードは選択式()
    {
        var (vm, paths, window) = await OpenAsync("適用と履歴");
        var box = Named<ComboBox>(window, "新規ファイルのエンコーディング");
        box.SelectedValue.Should().Be("utf-8");
        box.ItemCount.Should().Be(2);

        box.SelectedValue = "shift_jis";
        Dispatcher.UIThread.RunJobs();
        await vm.FlushPendingSaveAsync();

        (await LoadAsync(paths)).Encoding.NewFileEncoding.Should().Be("shift_jis");
    }

    [AvaloniaTheory(DisplayName = "F22: 選択肢に無い保存値も、表示されて失われない")]
    [InlineData("euc-jp")]
    [InlineData("UTF-8")]
    [InlineData("Shift_JIS")]
    public async Task 選択肢に無い文字コードも残す(string saved)
    {
        var (vm, paths, window) = await OpenAsync("適用と履歴",
            new Settings { Encoding = new EncodingSettings { NewFileEncoding = saved } });
        var box = Named<ComboBox>(window, "新規ファイルのエンコーディング");

        box.SelectedValue.Should().Be(saved);

        vm.MaxRevisionsText = "7"; // 別の項目の自動保存に巻き込まれても変わらない
        await vm.FlushPendingSaveAsync();
        var loaded = await LoadAsync(paths);
        loaded.Encoding.NewFileEncoding.Should().Be(saved);
    }

    [AvaloniaFact(DisplayName = "F23: settings.json を保存していないあいだ、タブの一覧に印が出る")]
    public async Task 未保存の印がタブに出る()
    {
        var (vm, _, window) = await OpenAsync("一般");
        var tab = Tab(window, "詳細（settings.json）");
        Mark(tab).IsEffectivelyVisible.Should().BeFalse();

        vm.JsonText += " ";
        Dispatcher.UIThread.RunJobs();
        Mark(tab).IsEffectivelyVisible.Should().BeTrue();
        Mark(Tab(window, "適用後に実行するコマンド")).IsEffectivelyVisible.Should().BeFalse();
    }

    [AvaloniaFact(DisplayName = "F24: 既定に戻すボタンは詳細タブにあり、他のタブには出ない")]
    public async Task 既定に戻すは詳細タブ()
    {
        var (_, _, window) = await OpenAsync("一般");
        ResetButtons(window).Should().BeEmpty();

        Select(window, "詳細（settings.json）");
        ResetButtons(window).Should().ContainSingle().Which.Classes.Should().NotContain("danger");
    }

    [AvaloniaFact(DisplayName = "F28: 観点の欄に見出しがあり、指示文は高さの上限なしで伸びる")]
    public async Task 観点の欄の見出し()
    {
        var (_, _, window) = await OpenAsync("依頼の観点");
        var texts = Visuals<TextBlock>(window).Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();

        texts.Should().Contain("名前（チップに出る短い名前）").And.Contain("一言の説明（チップの吹き出し）");
        Named<TextBox>(window, "観点の指示文").MaxHeight.Should().Be(double.PositiveInfinity);
    }

    [AvaloniaFact(DisplayName = "F35: プロジェクトが無いときは、トークン数が出ない理由を示し、本文は折り返す")]
    public async Task テンプレートの理由と折り返し()
    {
        var (_, _, window) = await OpenAsync("依頼文のテンプレート");

        Named<TextBlock>(window, "トークン数を表示できない理由").IsEffectivelyVisible.Should().BeTrue();
        var body = Named<TextBox>(window, "テンプレート本文");
        body.GetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty).Should().Be(ScrollBarVisibility.Disabled);
    }

    [AvaloniaFact(DisplayName = "F36: 押せないチェックは、チェック済みでもアクセント色で塗らない")]
    public async Task 無効のチェックは灰色()
    {
        var (_, _, window) = await OpenAsync("クリップボード監視");
        var box = Named<CheckBox>(window, "クリップボード監視で検知したら自動で解析する");
        box.IsEffectivelyEnabled.Should().BeFalse();
        box.IsChecked.Should().BeTrue();

        var fill = box.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Box").Background;

        window.TryFindResource("TextDisabled", window.ActualThemeVariant, out var disabled).Should().BeTrue();
        ((ISolidColorBrush)fill!).Color.Should().Be(((ISolidColorBrush)disabled!).Color);
    }

    [AvaloniaFact(DisplayName = "F36: プロジェクトが無いときの統計は「このプロジェクト」と言わない")]
    public async Task 統計の空の案内()
    {
        var (_, _, window) = await OpenAsync("統計");
        var texts = Visuals<TextBlock>(window).Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();

        texts.Should().Contain("プロジェクトを登録すると表示されます")
            .And.NotContain("このプロジェクトの履歴がまだありません");
    }

    // ---- ヘルパ ----

    private async Task<(SettingsViewModel Vm, AppPaths Paths, SettingsWindow Window)> OpenAsync(string tab, Settings? settings = null)
    {
        var paths = new AppPaths(System.IO.Path.Combine(_root, Guid.NewGuid().ToString("N")));
        paths.EnsureCoreDirectoriesExist();
        await new SettingsStore(paths).SaveAsync(settings ?? new Settings());
        var vm = new SettingsViewModel(paths, new NoDialogs(), new AvaloniaUiServices());
        await vm.InitializeAsync();
        var window = _windows.Track(new SettingsWindow(vm) { Width = 940, Height = 720 });
        window.Show();
        // 画面は表示のときにも読み込み直す（Loaded）。後から届いて書き換えをつぶさないよう、落ち着くまで待つ。
        for (var i = 0; i < 25; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Select(window, tab);
        await vm.FlushPendingSaveAsync();
        return (vm, paths, window);
    }

    private static async Task<Settings> LoadAsync(AppPaths paths) => (await new SettingsStore(paths).LoadAsync()).Value;

    private static IEnumerable<T> Visuals<T>(Visual root) where T : Visual => root.GetVisualDescendants().OfType<T>();

    private static T Named<T>(Window window, string name) where T : Control
        => Visuals<T>(window).Single(c => AutomationProperties.GetName(c) == name);

    private static TabItem Tab(Window window, string header)
        => Visuals<TabControl>(window).First(t => t.Name == "CategoryTabControl")
            .Items.OfType<TabItem>().Single(t => Equals(t.Header, header));

    private static void Select(Window window, string header)
    {
        Visuals<TabControl>(window).First(t => t.Name == "CategoryTabControl").SelectedItem = Tab(window, header);
        Dispatcher.UIThread.RunJobs();
    }

    private static Ellipse Mark(TabItem tab) => Visuals<Ellipse>(tab).Single(e => e.Classes.Contains("unsavedMark"));

    private static IEnumerable<Button> ResetButtons(Window window)
        => Visuals<Button>(window).Where(b => Equals(b.Content, "すべての設定を既定に戻す") && b.IsEffectivelyVisible);

    private sealed class NoDialogs : IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string actionLabel) => Task.FromResult(false);
        public Task<bool> ConfirmDestructiveAsync(string title, string message, string actionLabel) => Task.FromResult(false);
        public Task<bool?> ConfirmThreeWayAsync(string title, string message, string yesLabel, string noLabel) => Task.FromResult<bool?>(null);
        public Task<string?> PromptAsync(string title, string message, string? initial = null) => Task.FromResult(initial);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<string?> PickFileAsync(string title, IReadOnlyList<string>? extensions = null) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title, string suggestedFileName, IReadOnlyList<string>? extensions = null) => Task.FromResult<string?>(null);
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
    }
}
