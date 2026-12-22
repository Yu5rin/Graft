using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Graft.Infra;
using Graft.ViewModels;

namespace Graft.Views;

/// <summary>
/// 設定画面（仕様書14章）。DataContextには<see cref="SettingsViewModel"/>を受け取る。
/// v2.0のWPF版からの移植（19章 L3）。
///
/// 即時反映方式への移行に伴い、「閉じる」ボタン・Escapeキー・ウィンドウの×
/// （<see cref="Window.Closing"/>）の3経路が共有していた「未保存の変更を確認する」処理は
/// 撤去した。即時反映方式では変更のたびに（デバウンスを挟みつつ）保存されるため、
/// 「未保存の変更」という状態自体が存在しない。3経路とも、保留中の自動保存があれば
/// <see cref="SettingsViewModel.FlushPendingSaveAsync"/>で待たずに確定させてから、
/// 確認なしでそのままウィンドウを閉じる。<see cref="Window.Closing"/>は同期イベントで
/// 非同期の確定処理を待てないため、一旦<c>e.Cancel = true</c>で止め、確定が済んでから
/// <see cref="_closeApproved"/>を立てて改めて<see cref="Close()"/>を呼び直す構造は維持する
/// （3経路が同じ入口を通ることの検証価値は保存確認の有無に関わらず残るため）。
/// </summary>
public partial class SettingsWindow : Window
{
    // trueの間はClosingハンドラを素通りさせる（確定済み、または確定後の再Close呼び出し）。
    private bool _closeApproved;

    // 左の一覧の検索。テンプレートが適用されるまでは無い。
    private TextBox? _searchBox;

    /// <summary>headlessテスト・デザイナ用の引数なしコンストラクタ。</summary>
    public SettingsWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnTunnelKeyDown, RoutingStrategies.Tunnel);
        CategoryTabControl.TemplateApplied += OnTabListTemplateApplied;
        Closing += OnClosing;
        // 細かいユーザビリティ改善5: 開いた直後の初期フォーカスを最初のカテゴリタブへ当てる
        // （即時反映方式のため単一の既定ボタンが無く、入力欄も一意に決まらないため。
        // タブへフォーカスすれば矢印キーでカテゴリを移動できる）。TabControl自体は既定で
        // Focusable=falseのため、選択中のTabItem（GeneralTabItem）を対象にする。
        // headlessテスト・デザイナ用のこのコンストラクタでも効くよう、DataContextを必要としない
        // ここに置く（DataContextを持つコンストラクタ側にだけ置くと、テストで既定コンストラクタを
        // 直接使った場合にフォーカスが当たらなくなる）。
        Loaded += (_, _) => GeneralTabItem.Focus();
    }

    public SettingsWindow(SettingsViewModel viewModel) : this()
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        Loaded += async (_, _) =>
            await SafeHandler.RunAsync("設定画面の初期化", () => viewModel.InitializeAsync()).ConfigureAwait(true);

        // 保存メッセージは、開いたあとに利用者が操作したときだけ出す（SettingsViewModelの同名メンバのコメント参照）。
        viewModel.ResetUserInteraction();
        AddHandler(PointerPressedEvent, (_, _) => viewModel.NoteUserInteraction(), RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) viewModel.NoteUserInteraction();
        }, RoutingStrategies.Tunnel);

        // 不具合3: 「再起動」ボタン。ViewModelはAvaloniaのApplication型に依存させない方針のため
        // （SettingsViewModel.RestartRequestedのコメント参照）、実際の再起動はここ（コードビハインド）
        // からApp.RequestRestartへ委譲する（AboutView.OnLogViewerRequestedと同じ役割分担）。
        // SettingsViewModel自体は常駐インスタンスとして使い回される（StartupCoordinator.OpenSettings
        // 参照）一方、SettingsWindowは開くたびに新規生成されるため、購読したままだと設定画面を
        // 複数回開いた分だけハンドラが多重登録されてしまう。ウィンドウが閉じたら必ず解除する。
        viewModel.RestartRequested += OnRestartRequested;
        Closed += (_, _) => viewModel.RestartRequested -= OnRestartRequested;
    }

    // 理由はイベントが運んでくる（RestartReasonのコメント参照）。このウィンドウは、データ保存先の
    // 移行と自動更新の両方の再起動要求を受け取るため、ここで文言を決め打ちにはできない。
    private static void OnRestartRequested(object? sender, RestartRequestedEventArgs e)
    {
        if (Avalonia.Application.Current is App app) app.RequestRestart(e.Reason);
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => _ = CloseAsync();

    private void OnTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        // 検索中の Esc は、まず検索を消す。空なら従来どおり画面を閉じる。
        if (!string.IsNullOrEmpty(_searchBox?.Text))
        {
            _searchBox.Text = string.Empty;
            e.Handled = true;
            return;
        }
        _ = CloseAsync();
    }

    private void OnTabListTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        var search = e.NameScope.Find<TextBox>("PART_Search");
        var noMatch = e.NameScope.Find<TextBlock>("PART_NoMatch");
        var content = e.NameScope.Find<Border>("PART_ContentFrame");
        var headings = e.NameScope.Find<Canvas>("PART_Headings");
        if (search is null || noMatch is null || content is null || headings is null) return;

        _searchBox = search;
        var list = new SettingsTabList(CategoryTabControl, headings);
        search.TextChanged += (_, _) =>
        {
            var found = list.Filter(search.Text);
            noMatch.IsVisible = !found;
            content.IsVisible = found;
        };
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved) return; // 確定済みの本物のClose呼び出しなのでそのまま閉じさせる

        // ×ボタンでのCloseは同期的に発火するため、ここでは一旦キャンセルし、
        // 非同期の確定処理（CloseAsync）を経てから改めてClose()する。
        e.Cancel = true;
        _ = CloseAsync();
    }

    /// <summary>
    /// 閉じるボタン・Escape・×の共通入口。保留中の自動保存（デバウンス待ち）があれば
    /// 待たずに確定させてから、実際にウィンドウを閉じる。
    /// </summary>
    private async Task CloseAsync()
    {
        if (_closeApproved) return; // 二重に呼ばれても再入しない

        if (DataContext is SettingsViewModel viewModel)
        {
            await SafeHandler.RunAsync(
                "設定を閉じる", () => viewModel.FlushPendingSaveAsync()).ConfigureAwait(true);
        }

        _closeApproved = true;
        Close();
    }
}
