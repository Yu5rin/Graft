using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Graft.Infra;
using Graft.Platform;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;
using Graft.Views.SettingsPanels;
using Xunit;

namespace Graft.UiTests;

/// <summary>
/// 設定画面の見た目と操作の回帰テスト（1.3.8）。画面の部品と保存された settings.json を通して確かめる。
/// </summary>
public sealed class SettingsScreenTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "GraftSettingsScreen", Guid.NewGuid().ToString("N"));
    private readonly ShownWindowTracker _windows = new();

    public void Dispose()
    {
        _windows.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    // ---- 1. VBA 連携の「詳しい調整」と秒の表示 ----

    [AvaloniaFact(DisplayName = "VBA 連携: 数値の欄は閉じた「詳しい調整」の中にあり、切り替えは外にある")]
    public async Task 数値の欄は詳しい調整の中にある()
    {
        var (_, _, window) = await OpenAsync("VBA 連携");

        var expander = Visuals<Expander>(window).Single(e => AutomationProperties.GetName(e) == "詳しい調整");
        expander.IsExpanded.Should().BeFalse("既定は閉じる");
        Visuals<TextBox>(Visuals<VbaSettingsView>(window).Single()).Where(t => t.IsEffectivelyVisible)
            .Should().BeEmpty("閉じている間は数値の欄を出さない");
        Visuals<CheckBox>(window).Single(c => AutomationProperties.GetName(c) == "Excel VBA 連携を有効にする")
            .IsEffectivelyVisible.Should().BeTrue();

        expander.IsExpanded = true;
        Dispatcher.UIThread.RunJobs();

        var boxes = Visuals<TextBox>(expander).ToList();
        boxes.Should().HaveCount(14);
        boxes.Should().OnlyContain(b => HelpTip.GetStandard(b) != null && HelpTip.GetDetailed(b) != null);
    }

    [AvaloniaTheory(DisplayName = "VBA 連携: ミリ秒の設定は秒で見せ、開いて閉じただけでは値が変わらない")]
    [InlineData(5000, "5")]
    [InlineData(1500, "1.5")]
    [InlineData(1234, "1.234")]
    public async Task ミリ秒は秒で見せる(int milliseconds, string shown)
    {
        var (vm, paths, window) = await OpenAsync("VBA 連携", new Settings { Vba = new VbaSettings { ComTimeoutMs = milliseconds } });
        var before = File.GetLastWriteTimeUtc(paths.SettingsFilePath);
        var box = ExpandAndFind(window, "Excel の再試行の上限（秒）");

        box.Text.Should().Be(shown);
        box.Focus();
        Visuals<TextBox>(window).Single(t => AutomationProperties.GetName(t) == "Excel の呼び出し全体の時間切れ（秒）").Focus();
        await vm.FlushPendingSaveAsync();
        window.Close();
        Dispatcher.UIThread.RunJobs();

        (await LoadAsync(paths)).Vba.ComTimeoutMs.Should().Be(milliseconds);
        File.GetLastWriteTimeUtc(paths.SettingsFilePath).Should().Be(before, "変えていないので書き込まない");
    }

    [AvaloniaFact(DisplayName = "VBA 連携: 秒の欄に小数を入れるとミリ秒で保存される")]
    public async Task 秒の小数はミリ秒で保存される()
    {
        var (vm, paths, window) = await OpenAsync("VBA 連携");
        var box = ExpandAndFind(window, "Excel の再試行の上限（秒）");

        Type(window, box, "1.5");
        await vm.FlushPendingSaveAsync();

        (await LoadAsync(paths)).Vba.ComTimeoutMs.Should().Be(1500);
    }

    [AvaloniaTheory(DisplayName = "VBA 連携: 範囲外や数でない値は保存せず、秒で知らせて「詳しい調整」を開く")]
    [InlineData("0.5")]
    [InlineData("31")]
    [InlineData("あ")]
    [InlineData("99999999999999999999")]
    public async Task 範囲外は保存せず開いて見せる(string input)
    {
        var (vm, paths, window) = await OpenAsync("VBA 連携");
        var box = ExpandAndFind(window, "Excel の再試行の上限（秒）");
        var expander = Visuals<Expander>(window).Single(e => AutomationProperties.GetName(e) == "詳しい調整");
        Type(window, box, input);
        expander.IsExpanded = false;
        await vm.FlushPendingSaveAsync();
        Dispatcher.UIThread.RunJobs();

        (await LoadAsync(paths)).Vba.ComTimeoutMs.Should().Be(5000);
        vm.ValidationIssues.Should().ContainSingle().Which.Detail.Should().Contain("1〜30 秒");
        expander.IsExpanded.Should().BeTrue();

        // 別のタブから戻ってきても、誤りが残っていれば開いている。
        Select(window, "一般");
        expander.IsExpanded = false;
        Select(window, "VBA 連携");
        expander.IsExpanded.Should().BeTrue();
    }

    // ---- 2. クリップボード監視 ----

    [AvaloniaFact(DisplayName = "クリップボード監視: オフの間は下の3項目を操作できず、値は保たれる")]
    public async Task 監視がオフなら下の項目は無効()
    {
        var (vm, _, window) = await OpenAsync("クリップボード監視", new Settings
        {
            ClipboardWatch = new ClipboardWatchSettings { Enabled = false, Action = "passive", AutoParse = false },
        });
        var view = Visuals<ClipboardSettingsView>(window).Single();
        var controls = new Control[]
        {
            Visuals<ComboBox>(view).Single(),
            Visuals<CheckBox>(view).Single(c => AutomationProperties.GetName(c) == "クリップボード監視で検知したら自動で解析する"),
            Visuals<CheckBox>(view).Single(c => AutomationProperties.GetName(c) == "クリップボード監視で検知したら前面に表示する"),
        };

        controls.Should().OnlyContain(c => !c.IsEffectivelyEnabled);

        vm.ClipboardWatchEnabled = true;
        Dispatcher.UIThread.RunJobs();
        controls.Should().OnlyContain(c => c.IsEffectivelyEnabled == vm.IsClipboardWatchSupported);
        vm.SelectedClipboardAction.Should().Be("passive");
        vm.ClipboardAutoParse.Should().BeFalse();
    }

    // ---- 3. すべての設定を既定に戻す ----

    [AvaloniaFact(DisplayName = "既定に戻す: ボタン名が全体を指し、確認は「キャンセルが既定」の形を使う")]
    public async Task すべての設定を既定に戻す()
    {
        var dialogs = new RecordingDialogs();
        var (vm, paths, window) = await OpenAsync("詳細（settings.json）", new Settings { Theme = "nord" }, dialogs);
        var button = Visuals<Button>(window).Single(b => Equals(b.Content, "すべての設定を既定に戻す"));

        button.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();

        dialogs.Destructive.Should().ContainSingle();
        dialogs.Destructive[0].Should().Contain("すべてのタブ").And.NotContain("マッチング").And.NotContain("安全機構");
        (await LoadAsync(paths)).Theme.Should().Be("nord", "キャンセルしたので変わらない");
    }

    // ---- 4. 検索と区切り ----

    [AvaloniaFact(DisplayName = "検索: まだ開いていないタブの説明文でも絞り込み、最初の該当タブを開く。消すと戻る")]
    public async Task 検索でタブを絞り込む()
    {
        var (_, _, window) = await OpenAsync("一般");
        var search = SearchBox(window);

        search.Text = "ログレベル";
        Dispatcher.UIThread.RunJobs();
        VisibleHeaders(window).Should().Equal("詳細（settings.json）");
        Tabs(window).SelectedItem.Should().BeOfType<TabItem>().Which.Header.Should().Be("詳細（settings.json）");

        // 閉じた「詳しい調整」の中の項目名も対象。
        search.Text = "控えの世代数";
        Dispatcher.UIThread.RunJobs();
        VisibleHeaders(window).Should().Equal("VBA 連携");

        search.Text = "どこにも無い言葉";
        Dispatcher.UIThread.RunJobs();
        VisibleHeaders(window).Should().BeEmpty();
        Visuals<TextBlock>(window).Single(t => t.Text == "見つかりません").IsEffectivelyVisible.Should().BeTrue();

        search.Text = string.Empty;
        Dispatcher.UIThread.RunJobs();
        VisibleHeaders(window).Should().HaveCount(14);
        Visuals<TextBlock>(window).Single(t => t.Text == "見つかりません").IsEffectivelyVisible.Should().BeFalse();
    }

    [AvaloniaFact(DisplayName = "検索: Esc はまず検索を消し、空なら画面を閉じる")]
    public async Task Escはまず検索を消す()
    {
        var (_, _, window) = await OpenAsync("一般");
        var closed = false;
        window.Closed += (_, _) => closed = true;
        var search = SearchBox(window);
        search.Focus();
        search.Text = "テーマ";

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        search.Text.Should().BeNullOrEmpty();
        closed.Should().BeFalse();

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        closed.Should().BeTrue();
    }

    [AvaloniaFact(DisplayName = "一覧: 見出しは4つで、矢印キーは見出しを飛ばして全タブに届く（800x600）")]
    public async Task 見出しは選ばれず全タブに届く()
    {
        var (_, _, window) = await OpenAsync("一般", width: 800, height: 600);
        var headings = Visuals<TextBlock>(window).Where(t => t.Classes.Contains("tabGroupHeading")).ToList();
        headings.Select(h => h.Text).Should().Equal("全般", "AI への依頼", "連携", "その他");
        headings.Should().OnlyContain(h => !h.Focusable && AutomationProperties.GetAccessibilityView(h) == AccessibilityView.Raw);

        var items = Tabs(window).Items.OfType<TabItem>().ToList();
        items[0].Focus();
        for (var i = 1; i < items.Count; i++)
        {
            window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            items[i].IsFocused.Should().BeTrue($"{items[i].Header} に届くこと");
        }

        var last = items[^1];
        var scroll = last.FindAncestorOfType<ScrollViewer>()!;
        var bottom = last.TranslatePoint(new Point(0, last.Bounds.Height), scroll)!.Value.Y;
        bottom.Should().BeLessThanOrEqualTo(scroll.Bounds.Height + 1, "フォーカスしたタブはスクロールして見える");
    }

    // ---- 5. 更新とバージョン情報 ----

    [AvaloniaFact(DisplayName = "更新とバージョン情報: 2つの切り替えに説明があり、見出しは他のタブと同じ書式")]
    public async Task バージョン情報の書式()
    {
        var (_, _, window) = await OpenAsync("更新とバージョン情報");
        var view = Visuals<AboutView>(window).Single();
        var texts = Visuals<TextBlock>(view).ToList();

        texts.Where(t => t.Classes.Contains("sectionHeading")).Select(t => t.Text)
            .Should().Equal("更新", "ログ", "使用ライブラリのライセンス表記");
        texts.Should().Contain(t => t.Classes.Contains("settingHint") && t.Text!.StartsWith("Graft を起動するたびに"));
        texts.Should().Contain(t => t.Classes.Contains("settingHint") && t.Text!.StartsWith("起動時の確認で新しい版が見つかると"));

        var button = Visuals<Button>(view).Single(b => Equals(b.Content, "今すぐ更新を確認"));
        var heading = texts.Single(t => t.Text == "ログ");
        var gap = heading.TranslatePoint(default, view)!.Value.Y - button.TranslatePoint(new Point(0, button.Bounds.Height), view)!.Value.Y;
        gap.Should().BeGreaterThanOrEqualTo(12, "「ログ」の見出しがボタンに接しないこと");
    }

    // ---- 6. ホットキーの読み取り ----

    [AvaloniaTheory(DisplayName = "ホットキー: 押した組み合わせを、登録側が読める書式で取り込む")]
    [InlineData(PhysicalKey.K, RawInputModifiers.Control | RawInputModifiers.Shift, "Ctrl+Shift+K")]
    [InlineData(PhysicalKey.Digit1, RawInputModifiers.Control | RawInputModifiers.Alt, "Ctrl+Alt+1")]
    [InlineData(PhysicalKey.F12, RawInputModifiers.Alt | RawInputModifiers.Meta, "Alt+Win+F12")]
    public async Task ホットキーを読み取る(PhysicalKey key, RawInputModifiers modifiers, string expected)
    {
        var (vm, paths, window) = await OpenAsync("一般");
        var box = Visuals<TextBox>(window).Single(t => AutomationProperties.GetName(t) == "グローバルホットキー");
        box.Focus();

        window.KeyPressQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();

        box.Text.Should().Be(expected);
        await vm.FlushPendingSaveAsync();
        (await LoadAsync(paths)).Hotkey.Should().Be(expected);
        var parser = typeof(Graft.Platform.Linux.LinuxGlobalHotkeys).GetMethod(
            "ParseGesture", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        parser.Invoke(null, new object[] { expected }).Should().NotBeNull();
    }

    [AvaloniaFact(DisplayName = "ホットキー: 修飾キーだけや読めないキーでは変えず、Delete/Backspace で空にし、Tab は移動する")]
    public async Task ホットキー欄のキー操作()
    {
        var (vm, paths, window) = await OpenAsync("一般");
        var box = Visuals<TextBox>(window).Single(t => AutomationProperties.GetName(t) == "依頼文コピーのホットキー");
        box.Focus();

        window.KeyPressQwerty(PhysicalKey.ControlLeft, RawInputModifiers.Control);
        window.KeyPressQwerty(PhysicalKey.ShiftLeft, RawInputModifiers.Control | RawInputModifiers.Shift);
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
        window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.None);
        window.KeyTextInput("v");
        Dispatcher.UIThread.RunJobs();
        box.Text.Should().Be("Ctrl+Shift+C");

        // 日本語入力がオンのとき（Key が ImeProcessed）は、物理キーから読む。
        box.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent, Source = box,
            Key = Key.ImeProcessed, PhysicalKey = PhysicalKey.J, KeyModifiers = KeyModifiers.Control,
        });
        box.Text.Should().Be("Ctrl+J");

        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        box.Text.Should().BeNullOrEmpty();
        await vm.FlushPendingSaveAsync();
        (await LoadAsync(paths)).PromptHotkey.Should().BeEmpty();

        window.KeyPressQwerty(PhysicalKey.B, RawInputModifiers.Alt);
        window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        box.Text.Should().BeNullOrEmpty();

        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
        Dispatcher.UIThread.RunJobs();
        box.IsFocused.Should().BeFalse("Shift+Tab で前の欄へ移れる");
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        box.IsFocused.Should().BeTrue("Tab で戻れる");
    }

    // ---- 7. 字下げ ----

    [AvaloniaFact(DisplayName = "VBA 連携: 見出しの直下の説明は字下げしない")]
    public async Task 見出し直下の説明は字下げしない()
    {
        var (_, _, window) = await OpenAsync("VBA 連携");
        var view = Visuals<VbaSettingsView>(window).Single();
        var checkedCount = 0;
        foreach (var panel in view.GetLogicalDescendants().OfType<StackPanel>())
        {
            var children = panel.Children;
            for (var i = 1; i < children.Count; i++)
            {
                if (children[i - 1] is TextBlock heading && heading.Classes.Contains("sectionHeading")
                    && children[i] is TextBlock hint && hint.Classes.Contains("settingHint") && hint.IsEffectivelyVisible)
                {
                    hint.Margin.Left.Should().Be(0, hint.Text);
                    checkedCount++;
                }
            }
        }
        checkedCount.Should().BeGreaterThanOrEqualTo(3);
    }

    // ---- ヘルパ ----

    private async Task<(SettingsViewModel Vm, AppPaths Paths, SettingsWindow Window)> OpenAsync(
        string tab, Settings? settings = null, IDialogService? dialogs = null, double width = 940, double height = 720)
    {
        var paths = new AppPaths(Path.Combine(_root, Guid.NewGuid().ToString("N")));
        paths.EnsureCoreDirectoriesExist();
        await new SettingsStore(paths).SaveAsync(settings ?? new Settings());
        var vm = new SettingsViewModel(paths, dialogs ?? new RecordingDialogs(), new AvaloniaUiServices())
        {
            VbaSupportProbe = static () => true,
        };
        await vm.InitializeAsync();
        var window = _windows.Track(new SettingsWindow(vm) { Width = width, Height = height });
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Select(window, tab);
        await vm.FlushPendingSaveAsync();
        return (vm, paths, window);
    }

    private static async Task<Settings> LoadAsync(AppPaths paths) => (await new SettingsStore(paths).LoadAsync()).Value;

    private static IEnumerable<T> Visuals<T>(Visual root) where T : Visual => root.GetVisualDescendants().OfType<T>();

    private static TabControl Tabs(Window window) => Visuals<TabControl>(window).First(t => t.Name == "CategoryTabControl");

    private static TextBox SearchBox(Window window)
        => Visuals<TextBox>(window).Single(t => AutomationProperties.GetName(t) == "設定を検索");

    private static IEnumerable<string?> VisibleHeaders(Window window)
        => Tabs(window).Items.OfType<TabItem>().Where(t => t.IsVisible).Select(t => t.Header as string);

    private static void Select(Window window, string header)
    {
        var tabs = Tabs(window);
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, header));
        Dispatcher.UIThread.RunJobs();
    }

    private static TextBox ExpandAndFind(Window window, string name)
    {
        Visuals<Expander>(window).Single(e => AutomationProperties.GetName(e) == "詳しい調整").IsExpanded = true;
        Dispatcher.UIThread.RunJobs();
        return Visuals<TextBox>(window).Single(t => AutomationProperties.GetName(t) == name);
    }

    private static void Type(Window window, TextBox box, string text)
    {
        box.Focus();
        box.Text = text;
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class RecordingDialogs : IDialogService
    {
        public List<string> Destructive { get; } = new();

        public Task<bool> ConfirmAsync(string title, string message, string actionLabel) => Task.FromResult(false);

        public Task<bool> ConfirmDestructiveAsync(string title, string message, string actionLabel)
        {
            Destructive.Add(message);
            return Task.FromResult(false);
        }

        public Task<bool?> ConfirmThreeWayAsync(string title, string message, string yesLabel, string noLabel)
            => Task.FromResult<bool?>(null);

        public Task<string?> PromptAsync(string title, string message, string? initial = null) => Task.FromResult(initial);

        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<string?> PickFileAsync(string title, IReadOnlyList<string>? extensions = null) => Task.FromResult<string?>(null);

        public Task<string?> SaveFileAsync(string title, string suggestedFileName, IReadOnlyList<string>? extensions = null)
            => Task.FromResult<string?>(null);

        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
    }
}
