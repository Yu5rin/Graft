using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Graft.Infra;
using Graft.ViewModels;

namespace Graft.Views;

/// <summary>
/// 新シェルレイアウトのメインウィンドウ（仕様書9.2）。サイドバー・サイドビュー・エディタ領域・
/// 接ぎ木パネル・ステータスバーを1つのGridに束ね、ウィンドウ位置・ペイン幅・パネル高さの
/// 復元/保存（9.6・3.2）を担う。キーボード操作（9.5・附録A）は
/// ShellWindow.Keyboard.cs に分割する（1ファイル400行上限のため）。
/// v2.0のWPF版からの移植（19章 L3）。
/// </summary>
public partial class ShellWindow : Window
{
    // 要望1（実機からの改善要望）: GridSplitterでドラッグして潰せる下限。
    // 0まで潰せると二度と戻せなくなって詰む（マウスで再び広げる手がかりが無くなる）ため、
    // サイドビュー・接ぎ木パネルそれぞれに「これ以上は狭められない」下限を設ける。
    // サイドビュー: 履歴・検索ペインのフィルタ用ドロップダウン等が実機でも窮屈にならない
    // 最小幅として180pxを採用（既定値260pxの約7割）。
    internal const double SideViewMinWidth = 180;
    // 接ぎ木パネル: ヘッダー約36px＋パッチ行が最低2〜3件見える高さとして120pxを採用。
    internal const double GraftPanelMinHeight = 120;
    // 接ぎ木パネル（右配置）: ヘッダーのボタン群（開閉・配置切替・修正を依頼・プレビュー・適用）が
    // 横一列に並ぶため、下配置の120pxのような狭さは許容できない。仕様書の目安値は240pxだったが、
    // 実機検証（Xvfb）でボタンを1つずつ幅を変えながら実測したところ、240pxは疎か350pxでも
    // 「適用」ボタン（最重要の操作）自体が右パネルの外へはみ出して押せなくなることを確認した。
    // 420pxで初めて「適用」まで含めた全ボタンが収まったため、この実測値を最小幅として採用する
    // （目安の240pxをそのまま使うと、右配置で唯一の操作手段である「適用」が押せない状態に
    // なってしまうため、実機の結果を優先した）。
    internal const double GraftPanelMinWidth = 420;

    // 9.2/3.2: サイドビュー幅・接ぎ木パネルの高さ・幅は ProjectPaneLayout の
    // SideViewWidth/GraftPanelHeight/GraftPanelWidth に記憶する。
    // 既定の460pxはGraftPanelMinWidth（420px、実機検証済み）にヘッダーの余白分を足した値。
    private double _sideViewWidth = 260;
    private double _graftPanelHeight = 260;
    private double _graftPanelWidth = 460;

    // 上の3つは利用者が決めた寸法（layout.jsonへ保存する値）。下の3つは「こちらで列・行へ入れた寸法」で、
    // 列・行の指定値がこれと違っていれば利用者がスプリッタで変えたと分かる（AdoptUserPaneSizes）。
    // 実寸を読んで記憶しないのは、画面の幅が足りない間は利用者の幅より狭い値を列へ入れるため
    // （FitPaneWidths）と、折りたたみ中の行は見出しの高さしか無いため。NaNは「その列・行を使っていない」。
    private double _appliedSideViewWidth = double.NaN;
    private double _appliedGraftPanelWidth = double.NaN;
    private double _appliedGraftPanelHeight = double.NaN;

    // ウィンドウ本体の列の下限。XAMLの値（BodyGridの列3、EditorAreaGridの列0、サイドバーの幅）と一致させる。
    private const double SideBarWidth = 60;
    private const double SplitterWidth = 6;
    private const double MainColumnMinWidth = 320;
    private const double EditorColumnMinWidth = 200;
    // 接ぎ木を右に置いて開いている間の、エディタ列の下限。200pxだと差分も直し画面も数文字しか見えないため、
    // その間はサイドビュー（180pxまで）を先に縮めて本文の幅を残す。最小幅960pxで
    // 60+180+6+288+6+420=960px となり収まる。
    private const double EditorColumnMinWidthBesidePanel = 288;

    // 課題2: 「閉じたときの動作」設定。既定は"exit"（終了する）。StartupCoordinatorが
    // 起動時・設定変更時に設定する。設定は即時反映のため、ここは可変プロパティにする。
    private string _closeBehavior = "exit";

    /// <summary>
    /// ×で閉じたときの動作。"exit"（終了する）/ "tray"（タスクトレイに常駐する）。
    /// 設定画面での変更を即時に反映できるよう、StartupCoordinatorから都度書き換える。
    /// </summary>
    public string CloseBehavior { get => _closeBehavior; set => _closeBehavior = value; }

    /// <summary>
    /// トレイが実際に機能する環境かどうか。falseの場合、CloseBehaviorが"tray"であっても
    /// 実際には終了する（仕様書2.3の縮退）。プロセス起動中に変わることは無いため、
    /// StartupCoordinatorが起動時に一度だけ設定する。
    /// </summary>
    public bool IsTraySupported { get; set; }

    /// <summary>
    /// トレイメニューの「終了」等、CloseBehaviorの設定に関わらず必ず終了させたい経路から
    /// Close()を呼ぶ前にtrueにする。OnClosingがトレイへ隠す分岐を迂回するための目印。
    /// </summary>
    public bool IsForceClosing { get; set; }

    /// <summary>
    /// 課題1: 終了処理の経路（ウィンドウを閉じた／トレイメニューの終了）・レイアウト保存の
    /// 成否を記録するためのロガー。StartupCoordinator.StartAsyncが生成後に設定する
    /// （コンストラクタの時点ではまだLoggerが存在しないため）。未設定（null）でも
    /// 終了処理自体は通常どおり行う。
    /// 負荷下フレーク調査（案件A）: IndentGuideRenderer.Draw の防御的catchもこのロガーへ
    /// 記録できるよう、設定と同時にEditorHost内の<see cref="EditorPane"/>（XAMLで静的に
    /// 1つだけ配置。クラスコメント参照）へも橋渡しする。
    /// </summary>
    public Logger? Logger
    {
        get => _logger;
        set
        {
            _logger = value;
            if (EditorHost.Child is EditorPane pane) pane.Logger = value;
        }
    }

    private Logger? _logger;

    /// <summary>
    /// 終了処理（レイアウト保存を含む）を開始した時刻。トレイへ隠しただけ（実際には
    /// 終了しない）の場合は設定しない。起動側の「操作可能まで N ms」（StartupCoordinator.
    /// StartAsync）に対応する形で、終了処理全体の所要時間をログへ残すために
    /// StartupCoordinator.DisposeAsyncから参照する。
    /// </summary>
    public DateTime? ShutdownStartedAt { get; private set; }

    // AvaloniaのXAMLコンパイラは Row/ColumnDefinition の x:Name に対してフィールドを
    // 生成しない（コントロールではないため）。そのため寸法を書き換える定義は、
    // 名前を付けたGridから位置で取得する。
    private ColumnDefinition SideViewColumn => BodyGrid.ColumnDefinitions[1];
    private RowDefinition GraftSplitterRow => EditorAreaGrid.RowDefinitions[1];
    private RowDefinition GraftPanelRow => EditorAreaGrid.RowDefinitions[2];
    private ColumnDefinition GraftSplitterColumn => EditorAreaGrid.ColumnDefinitions[1];
    private ColumnDefinition GraftPanelColumn => EditorAreaGrid.ColumnDefinitions[2];

    /// <summary>headlessテスト・デザイナ用の引数なしコンストラクタ。</summary>
    public ShellWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnTunnelKeyDown, RoutingStrategies.Tunnel);
        InitializeProjectComboBoxWheel(); // ShellWindow.ProjectComboBox.cs参照。
        // ウィンドウの幅が変わったとき（BodyGrid）と、サイドビューの境界を動かしてエディタ側の幅が
        // 変わったとき（EditorAreaGrid）に、ペインの幅を収め直す。
        BodyGrid.SizeChanged += (_, _) => FitPaneWidths();
        EditorAreaGrid.SizeChanged += (_, _) => FitPaneWidths();
        // 実機で確認された指摘3: プロンプトテンプレートの選択に必ず3クリックかかっていた
        // （開く→項目を選ぶ→「コピー」を押す）。ダブルタップとEnterで「選んで即コピーして
        // 閉じる」を追加する（ProjectPane.axaml.csのOnDoubleTappedと同じ作法）。
        PromptTemplateListBox.DoubleTapped += OnPromptTemplateDoubleTapped;
        PromptTemplateListBox.KeyDown += OnPromptTemplateKeyDown;
    }

    public ShellWindow(ShellViewModel viewModel) : this()
    {
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

        Loaded += OnLoaded;
        Closing += OnClosing;
        viewModel.PropertyChanged += OnShellViewModelPropertyChanged;
        viewModel.Graft.RequestOpenQueue += OnRequestOpenQueue;
        viewModel.Graft.ApplyPreviewRequested += OnApplyPreviewRequested;
        // Excel VBA 連携（仕様書_VBA連携 7.1）: 「Excel ブックから追加」の選択画面。ViewModel は Window の型を知らないので、
        // 開く処理をここから渡す。
        viewModel.Graft.ProjectPane.ShowWorkbookPickerAsync = picker => new VbaWorkbookPickerWindow(picker).ShowAndConfirmAsync(this);
        // 「Excel 側の控えを見る…」（仕様書_ブックの情報と依頼の観点 7.4）。
        viewModel.Graft.ProjectPane.ShowRescueAsync = rescue => new VbaRescueWindow(rescue).ShowAndWaitAsync(this);
        // リボンの書き換えの確認（仕様書_ブックの情報と依頼の観点 16.9）。毎回出す。既定は「中止」。
        viewModel.Graft.ProjectPane.ShowRibbonRewriteAsync = rewrite => new VbaRibbonRewriteWindow(rewrite).ShowAndConfirmAsync(this);
        // 衝突ダイアログと、ボタンの文言を指定する確認（Push 失敗など。仕様書_VBA連携 7.3・7.5）。
        viewModel.Graft.ShowVbaConflictAsync = async request =>
            await new VbaConflictWindow(viewModel.Graft.CreateVbaConflictViewModel(request)).ShowAndResolveAsync(this).ConfigureAwait(true);
        viewModel.Graft.ChooseVbaAsync = async request =>
            await new VbaChoiceWindow(request, viewModel.Graft.ProjectPane.OpenWorkbookInExcel).ShowAndChooseAsync(this).ConfigureAwait(true);
        // ブックが開いているかの調べ直しの契機: Graft のウィンドウが前面になったとき（仕様書_VBA連携 7.6。
        // 定期的な監視はしない。間隔の制限は ProjectPaneViewModel.RequestVbaBadgeRefresh が持つ）。
        Activated += (_, _) => viewModel.Graft.ProjectPane.RequestVbaBadgeRefresh();
        viewModel.Graft.RequestOpenContextCollect += OnRequestOpenContextCollect;
        viewModel.Graft.RequestFocusHistory += OnRequestFocusHistory;
        viewModel.RequestFocusSearchView += OnRequestFocusSearchView;
        viewModel.RequestFocusSideView += OnRequestFocusSideView;
        viewModel.RequestOpenShortcuts += OnRequestOpenShortcuts;
        viewModel.RequestOpenManual += OnRequestOpenManual;
        viewModel.RequestEditorShortcut += OnRequestEditorShortcut;
        // 画面上のチュートリアル（コーチマーク）。実体（ShellWindow.Tutorial.cs）は
        // Controlの座標計算等Avalonia固有の知識を要するためView側の責務とし、ここでは
        // ShellViewModel側からの要求（ツールバー「?」メニュー・コマンドパレット）を
        // StartTutorial()へ橋渡しするだけに留める。
        viewModel.RequestStartTutorial += (_, _) => StartTutorial();
        viewModel.QuickOpen.Opened += OnQuickOpenOpened;
        viewModel.CommandPalette.Opened += OnCommandPaletteOpened;
    }

    private ShellViewModel ViewModel => (ShellViewModel)DataContext!;

    /// <summary>4.10: キュー管理ウィンドウを開く（コマンドバー「キュー」ボタン）。</summary>
    private void OnRequestOpenQueue(object? sender, EventArgs e)
    {
        var window = new QueueWindow(ViewModel.Graft.Queue);
        _ = window.ShowDialog(this);
    }

    /// <summary>
    /// 課題1（設定「適用前にプレビューを表示する」）: ApplyAsyncからの適用前プレビュー要求を
    /// 受けて<see cref="ApplyPreviewWindow"/>を開き、結果（「適用」が押されたかどうか）を
    /// イベント引数のCompletionへ書き戻す。MainViewModelはWindowの型を知らないため、
    /// この橋渡しはBeforeApplyAsync/AfterApplyAsync（<see cref="ShellViewModel"/>）と同じく
    /// View側の責務とする。
    /// </summary>
    private async void OnApplyPreviewRequested(object? sender, ApplyPreviewRequestedEventArgs e)
    {
        var previewViewModel = new ApplyPreviewViewModel(e.PlansToApply, e.Settings, e.Ui);
        var window = new ApplyPreviewWindow(previewViewModel);
        var confirmed = await window.ShowAndConfirmAsync(this).ConfigureAwait(true);
        // 指摘4: 「今後は表示しない」がチェックされていれば、適用・キャンセルいずれで閉じても
        // 設定側（Settings.ShowPreview）をオフにする（ViewModel.ApplyPreviewDisableRequestedの
        // コメント参照）。
        if (window.DontShowAgainRequested) ViewModel.NotifyApplyPreviewDisableRequested();
        e.Completion.TrySetResult(confirmed);
    }

    /// <summary>10章: コンテキスト収集ウィンドウを開く（コマンドバー「ファイル」ボタン）。</summary>
    private void OnRequestOpenContextCollect(object? sender, ContextCollectOpenEventArgs e)
    {
        if (ViewModel.Graft.ContextCollect is null) return;

        // AIの「このファイルも見せて」（E710）から開かれた場合は、窓の初期化が終わったあとに
        // 求められたファイルを「内容も出す」へ設定する（ContextCollectWindowのコンストラクタ参照）。
        var window = new ContextCollectWindow(ViewModel.Graft.ContextCollect, e.RequestedPaths);
        _ = window.ShowDialog(this);
    }

    // 実機で確認された指摘6: F1で説明書を開くと、説明されている画面をモーダルに阻まれて
    // 触れず、「手順を読みながら操作する」という一番自然な読み方ができなかった
    // （ショートカット一覧も同様、開いている間はエディタ側を一切操作できない）。
    // 両方とも「見ながら他の操作をする」ことが前提の閲覧用ウィンドウで、本体の状態を
    // 変更する入力欄も持たないため非モーダル（Show）化の副作用が無く、この2つに限って
    // ShowDialogからShowへ切り替える。設定・コンテキスト収集は本体の状態（設定・
    // プロジェクト選択）と絡むため対象外とした（判断理由はタスク報告に記載）。
    // 同じものを二重に開けないよう、既に開いていればActivate()するだけに留め、
    // Closedで参照を外す。親（このShellWindow）を閉じると、Avaloniaの既定の複数ウィンドウ
    // シャットダウン動作（App.axaml.cs参照）によりOwnerを介して連動して閉じることを
    // 実機（Xvfb）で確認済み。
    private ShortcutsWindow? _shortcutsWindow;
    private ManualWindow? _manualWindow;

    /// <summary>Ctrl+/・ツールバーの「?」メニュー「キーボードショートカット一覧」。静的な内容のため専用ViewModelは持たない。</summary>
    /// <summary>
    /// コマンドパレットからのエディタ内の操作。キー操作（Ctrl+F・Ctrl+H・Ctrl+G・Ctrl+W）と同じ
    /// <see cref="EditorPane.TryHandleFromShell"/> へ、同じキーのイベントを渡す。
    /// </summary>
    private void OnRequestEditorShortcut(object? sender, string name)
    {
        var key = name switch
        {
            "Find" => Key.F,
            "Replace" => Key.H,
            "GoToLine" => Key.G,
            "CloseTab" => Key.W,
            _ => Key.None,
        };
        if (key == Key.None || EditorHost.Child is not EditorPane pane) return;
        pane.TryHandleFromShell(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = KeyModifiers.Control,
        });
    }

    private void OnRequestOpenShortcuts(object? sender, EventArgs e)
    {
        if (_shortcutsWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new ShortcutsWindow();
        _shortcutsWindow = window;
        window.Closed += (_, _) => _shortcutsWindow = null;
        window.Show(this);
    }

    /// <summary>
    /// 取扱説明書機能: F1・ツールバーの「?」メニュー「取扱説明書」。埋め込みリソースから
    /// 読み込んだ本文を静的表示するだけのため、ShortcutsWindowと同じく専用ViewModelは持たない。
    /// </summary>
    private void OnRequestOpenManual(object? sender, EventArgs e)
    {
        if (_manualWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new ManualWindow();
        _manualWindow = window;
        window.Closed += (_, _) => _manualWindow = null;
        window.Show(this);
    }

    /// <summary>9.2: 「履歴」ボタン・Ctrl+Shift+H。サイドバーの履歴ビューを開いて一覧へフォーカスする。</summary>
    private void OnRequestFocusHistory(object? sender, EventArgs e)
        => ViewModel.ShowSideView(SideViewKind.History); // 表示してフォーカスは OnRequestFocusSideView で移す。

    /// <summary>
    /// 「開く」操作でサイドビューを表示したあと、そのビューの入力先へフォーカスを移す。
    /// 折りたたみから表示へ戻った直後はレイアウトが未確定でFocus()が効かないため、
    /// レイアウト確定後まで遅延させる（検索ビューの OnRequestFocusSearchView と同じ事情）。
    /// </summary>
    private void OnRequestFocusSideView(object? sender, SideViewKind kind)
    {
        Dispatcher.UIThread.Post(() => FocusSideView(kind), DispatcherPriority.Background);
    }

    private void FocusSideView(SideViewKind kind)
    {
        Control target = kind switch
        {
            SideViewKind.Search => SearchViewControl.QueryBoxElement,
            SideViewKind.Explorer => ExplorerViewControl.TreeElement,
            SideViewKind.History => HistoryPaneControl.ListBoxElement,
            _ => ProjectPaneControl.ListBoxElement,
        };
        target.Focus();
    }

    /// <summary>
    /// 4.4: 検索ビュー（サイドバーの虫眼鏡アイコン・Ctrl+Shift+F）表示時に検索欄へフォーカスする。
    /// 折りたたみ/非表示から表示へ切り替わった直後はレイアウトが未確定のため、Focus()を
    /// 即座に呼んでも取れない（EditorPane.axaml.csのスクロール位置復元と同じ事情）。
    /// レイアウト確定後まで遅延させる。
    /// </summary>
    private void OnRequestFocusSearchView(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() => SearchViewControl.QueryBoxElement.Focus(), DispatcherPriority.Background);
    }

    /// <summary>
    /// クイックオープン（Ctrl+P）を開いた瞬間に検索欄へフォーカスする。
    /// オーバーレイが直前まで非表示だったため、検索ビュー表示時と同様レイアウト確定後まで遅延させる。
    /// </summary>
    private void OnQuickOpenOpened(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() => QuickOpenOverlayControl.QueryBoxElement.Focus(), DispatcherPriority.Background);
    }

    /// <summary>
    /// コマンドパレット（Ctrl+Shift+P）を開いた瞬間に検索欄へフォーカスする
    /// （<see cref="OnQuickOpenOpened"/>と同じ理由・同じ作法）。
    /// </summary>
    private void OnCommandPaletteOpened(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() => CommandPaletteOverlayControl.QueryBoxElement.Focus(), DispatcherPriority.Background);
    }

    /// <summary>
    /// 指摘3: プロンプトテンプレート一覧のダブルタップ。単クリック相当の選択
    /// （PromptTemplateListBox.SelectedItemバインド）はダブルタップの前段で既に届いているはずだが、
    /// ProjectPane.axaml.csのOnDoubleTappedと同じ理由で念のため明示的に選択を揃えてからコピーする。
    /// </summary>
    private void OnPromptTemplateDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not ShellViewModel || FindAncestor<ListBoxItem>(e.Source as Visual) is not
            { DataContext: PromptTemplateOptionViewModel item }) return;

        PromptTemplateListBox.SelectedItem = item;
        ExecutePromptCopy();
    }

    /// <summary>指摘3: プロンプトテンプレート一覧でのEnter確定。矢印キーでの選択移動はListBox既定の挙動のまま変えない。</summary>
    private void OnPromptTemplateKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ExecutePromptCopy();
    }

    private void ExecutePromptCopy()
    {
        if (DataContext is not ShellViewModel viewModel) return;
        var copyCommand = viewModel.Graft.PromptCopy?.CopyCommand;
        if (copyCommand is not null && copyCommand.CanExecute(null)) copyCommand.Execute(null);
    }

    private static T? FindAncestor<T>(Visual? node) where T : Visual
    {
        while (node is not null and not T)
        {
            node = node.GetVisualParent();
        }
        return node as T;
    }

    /// <summary>
    /// ApplyLayoutToWindow（保存済みレイアウトの反映）が完了したかどうか。既定はfalse。
    /// OnLoadedはGraft.InitializeAsync()（実ファイルI/Oを含む非同期処理）の完了を待ってから
    /// ApplyLayoutToWindowを呼ぶ非同期の経路のため、headlessテストがShow()直後に
    /// Dispatcher.UIThread.RunJobs()を1回呼ぶだけでは、まだこの反映が終わっていないことがある
    /// （実測で確認済み）。テストが「保存済みレイアウトの反映が確実に終わった状態」を
    /// 待ち合わせるための目印として公開する（GraftPanelPlacementTests.WaitForWindowLoaded参照）。
    /// publicなのは、CloseBehavior/IsTraySupported等ここまでのテスト向け公開プロパティと
    /// 同じ理由（Graft.UiTestsプロジェクトにInternalsVisibleToが無いため）。
    /// </summary>
    public bool IsLayoutApplied { get; private set; }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        await SafeHandler.RunAsync("シェルの初期化", async () =>
        {
            await ViewModel.Graft.InitializeAsync().ConfigureAwait(true);
            ApplyLayoutToWindow();
            IsLayoutApplied = true;
            // 起動直後にプロジェクト一覧が読めた段階で、VBA プロジェクトのブックが開いているかを調べる
            // （仕様書_VBA連携 7.6。待たない。Excel が無い環境・VBA プロジェクトが無いときは何もしない）。
            ViewModel.Graft.ProjectPane.RequestVbaBadgeRefresh();
        }).ConfigureAwait(true);
    }

    /// <summary>仕様書9.6: 保存済みレイアウトをウィンドウ・ペインへ反映する。</summary>
    private void ApplyLayoutToWindow()
    {
        var layout = ViewModel.Graft.Layout;
        var bounds = WindowLayoutStore.ResolveWindowBounds(layout, MinWidth, MinHeight, ViewModel.Ui.Screens);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint((int)bounds.Left, (int)bounds.Top);
        Width = bounds.Width;
        Height = bounds.Height;
        WindowState = layout.IsMaximized ? WindowState.Maximized : WindowState.Normal;

        var paneLayout = ViewModel.Graft.GetCurrentPaneLayout();
        _sideViewWidth = SafeLength(paneLayout.SideViewWidth, 260);
        // 配置（下／右）は先に反映する。IsGraftPanelOpenが既に真（パッチ解析済み等）だと
        // このSetterがOnShellViewModelPropertyChanged経由で一時的にApplyGraftPanelStateを
        // 呼ぶことがあるが、そのときに取り込む値（AdoptUserPaneSizes）があっても初期化前の
        // 仮の寸法でしかないため、直後の_graftPanelHeight/_graftPanelWidthへの代入で
        // 必ず上書きされる（保存値が最終的に勝つ）。
        ViewModel.GraftPanelPlacement = ShellViewModel.ParseGraftPanelPlacement(paneLayout.GraftPanelPlacement);
        _graftPanelHeight = SafeLength(paneLayout.GraftPanelHeight, 260);
        _graftPanelWidth = SafeLength(paneLayout.GraftPanelWidth, 460);
        ApplySideViewState();
        ApplyGraftPanelState();
    }

    /// <summary>
    /// サイドビューの折りたたみ・展開をColumnDefinitionへ反映する。
    /// 要望1: MinWidthも展開中(SideViewMinWidth)/折りたたみ中(0)で切り替える。
    /// 折りたたみ時にMinWidthを正の値のままにすると、直後のWidth=0への代入が
    /// MinWidthまで切り上げられてしまい「折りたたむと透明な帯が残る」不具合になる
    /// （GridSplitterのドラッグ下限と既存の折りたたみ機能が両立するようにするための対応）。
    /// </summary>
    private void ApplySideViewState()
    {
        AdoptUserPaneSizes();
        if (ViewModel.IsSideViewCollapsed)
        {
            SideViewColumn.MinWidth = 0;
            SideViewColumn.Width = new GridLength(0);
            SideViewSplitter.IsVisible = false;
            _appliedSideViewWidth = double.NaN;
        }
        else
        {
            SideViewColumn.MinWidth = SideViewMinWidth;
            SideViewColumn.Width = new GridLength(_sideViewWidth);
            SideViewSplitter.IsVisible = true;
            _appliedSideViewWidth = _sideViewWidth;
        }

        FitPaneWidths();
    }

    /// <summary>
    /// 接ぎ木パネルの折りたたみ・展開・配置（下／右）をRow/ColumnDefinitionへ反映し、
    /// パネル自体（GraftPanelControl、1インスタンスのみ）のGrid.Row/Grid.Columnを
    /// 現在の配置に合わせて付け替える。行・列を書き換える前に、利用者が変えた移動元の寸法を
    /// <see cref="AdoptUserPaneSizes"/>で取り込む。
    /// </summary>
    private void ApplyGraftPanelState()
    {
        AdoptUserPaneSizes();
        // いったん「使っていない」にして、展開する分岐だけが改めて値を入れる（右配置は列、下配置は行）。
        _appliedGraftPanelWidth = double.NaN;
        _appliedGraftPanelHeight = double.NaN;
        if (ViewModel.GraftPanelPlacement == GraftPanelPlacementKind.Right)
        {
            ApplyGraftPanelStateRight();
        }
        else
        {
            ApplyGraftPanelStateBottom();
        }

        FitPaneWidths();
    }

    /// <summary>
    /// 下配置（既定）。要望1: MinHeightもサイドビューと同じ理由で開閉に合わせて切り替える。
    /// 列側（右配置用）は常に幅0へたたみ、右配置用スプリッタも隠す。
    /// </summary>
    private void ApplyGraftPanelStateBottom()
    {
        GraftSplitterColumn.Width = new GridLength(0);
        GraftPanelColumn.MinWidth = 0;
        GraftPanelColumn.Width = new GridLength(0);
        GraftSplitterRight.IsVisible = false;

        if (ViewModel.IsGraftPanelOpen)
        {
            GraftPanelRow.MinHeight = GraftPanelMinHeight;
            GraftPanelRow.Height = new GridLength(_graftPanelHeight);
            _appliedGraftPanelHeight = _graftPanelHeight;
            GraftSplitterRow.Height = GridLength.Auto;
            GraftSplitter.IsVisible = true;
        }
        else
        {
            GraftPanelRow.MinHeight = 0;
            // 折りたたみ中の行の高さは、ヘッダーの実寸に合わせる（Auto）。以前は32px固定で、ヘッダーの
            // ボタン（実測約35px）の下端が切れていた。展開中のヘッダーは PaneHeaderHeight（36px）以上の
            // 成り行きの高さなので、Auto にすると開閉どちらでも同じ帯になる。ボタンをこの帯だけ低くする
            // 案は、展開中の見た目まで変わるため採らなかった。固定の36pxにしないのは、字体によって
            // ボタンが高くなる環境でも切れないようにするため。
            GraftPanelRow.Height = GridLength.Auto;
            GraftSplitterRow.Height = new GridLength(0);
            GraftSplitter.IsVisible = false;
        }

        Grid.SetRow(GraftPanelControl, 2);
        Grid.SetColumn(GraftPanelControl, 0);
    }

    /// <summary>
    /// 右配置（3列: サイドバー｜エディタ｜接ぎ木パネル）。展開時は列側を使い、行側（下配置用）は
    /// 常に高さ0へたたんで、エディタ行[0]がGrid全体の高さを占めるようにする。
    ///
    /// 折りたたみ時（利用者からの指摘2対応）: 以前は幅0まで完全にたたんでいたが、それだと
    /// 掴む対象が画面から消えてしまい、Ctrl+Jか配置切替ボタンの存在を知らないと二度と
    /// 展開できず「復帰しづらい」という利用者からの指摘があった。下配置の折りたたみと同じ
    /// ヘッダーの帯を画面下部に表示する（列側は幅0のまま・行側[2]をヘッダー高さへ）ことで、
    /// 右配置のままでも下配置と同じ手がかりで再展開できるようにする。
    /// 配置の設定値（GraftPanelPlacement）自体はRightのまま変えない。展開すると
    /// ApplyGraftPanelStateRightのIsGraftPanelOpen=true側の分岐へ戻り、列（右）配置が復活する。
    /// </summary>
    private void ApplyGraftPanelStateRight()
    {
        if (ViewModel.IsGraftPanelOpen)
        {
            GraftSplitterRow.Height = new GridLength(0);
            GraftPanelRow.MinHeight = 0;
            GraftPanelRow.Height = new GridLength(0);
            GraftSplitter.IsVisible = false;

            GraftPanelColumn.MinWidth = GraftPanelMinWidth;
            GraftPanelColumn.Width = new GridLength(_graftPanelWidth);
            _appliedGraftPanelWidth = _graftPanelWidth;
            GraftSplitterColumn.Width = GridLength.Auto;
            GraftSplitterRight.IsVisible = true;

            Grid.SetRow(GraftPanelControl, 0);
            Grid.SetColumn(GraftPanelControl, 2);
        }
        else
        {
            // 折りたたみ中は下配置の折りたたみ（ApplyGraftPanelStateBottomのelse側）と
            // 見た目を完全に揃える: 列側は幅0、行側[2]はヘッダー高さのみ、
            // パネル自体もGrid.Row=2/Grid.Column=0へ一時的に移す。
            GraftPanelColumn.MinWidth = 0;
            GraftPanelColumn.Width = new GridLength(0);
            GraftSplitterColumn.Width = new GridLength(0);
            GraftSplitterRight.IsVisible = false;

            GraftPanelRow.MinHeight = 0;
            // 折りたたみ中の行の高さは、ヘッダーの実寸に合わせる（Auto）。以前は32px固定で、ヘッダーの
            // ボタン（実測約35px）の下端が切れていた。展開中のヘッダーは PaneHeaderHeight（36px）以上の
            // 成り行きの高さなので、Auto にすると開閉どちらでも同じ帯になる。ボタンをこの帯だけ低くする
            // 案は、展開中の見た目まで変わるため採らなかった。固定の36pxにしないのは、字体によって
            // ボタンが高くなる環境でも切れないようにするため。
            GraftPanelRow.Height = GridLength.Auto;
            GraftSplitterRow.Height = new GridLength(0);
            GraftSplitter.IsVisible = false;

            Grid.SetRow(GraftPanelControl, 2);
            Grid.SetColumn(GraftPanelControl, 0);
        }
    }

    /// <summary>
    /// サイドビューと右配置の接ぎ木パネルを、ウィンドウの幅に収まる幅にする。
    ///
    /// Gridは固定幅の列を縮めないため、利用者の幅をそのまま入れると合計がウィンドウより広くなり、
    /// 右端のパネルがはみ出す（幅960・既定の260pxと460pxで約20px）。縮める順は、まず残り幅を受け持つ
    /// エディタ（<see cref="EditorColumnMinWidth"/>まで）、次に接ぎ木パネル（<see cref="GraftPanelMinWidth"/>
    /// まで）、それでも足りなければサイドビュー（<see cref="SideViewMinWidth"/>まで）。最後の段は、
    /// 右配置の接ぎ木を開いた最小幅960pxではサイドビューが最小になる。右配置の最小幅の合計は
    /// 60+180+6+288+6+420=960pxで960pxに収まる。
    /// ここで縮めた値は記憶しないので、ウィンドウを広げれば利用者の幅に戻る。
    /// </summary>
    private void FitPaneWidths()
    {
        var total = BodyGrid.Bounds.Width;
        if (total <= 0 || DataContext is not ShellViewModel) return;

        AdoptUserPaneSizes();
        var rightOpen = ViewModel.GraftPanelPlacement == GraftPanelPlacementKind.Right && ViewModel.IsGraftPanelOpen;
        // 右配置で展開中は、本体の列の下限をパネルの分まで引き上げる。サイドビューの境界を
        // ドラッグしても、パネルの居場所が無くなるところまでは広げられなくなる。
        var reserved = rightOpen
            ? EditorColumnMinWidthBesidePanel + SplitterWidth + GraftPanelMinWidth
            : MainColumnMinWidth;
        BodyGrid.ColumnDefinitions[3].MinWidth = reserved;
        this.GetControl<Grid>("EditorAreaGrid").ColumnDefinitions[0].MinWidth =
            rightOpen ? EditorColumnMinWidthBesidePanel : EditorColumnMinWidth;

        var side = 0.0;
        var sideSplitter = 0.0;
        if (!ViewModel.IsSideViewCollapsed)
        {
            sideSplitter = SplitterWidth;
            side = Math.Clamp(total - SideBarWidth - sideSplitter - reserved, SideViewMinWidth,
                Math.Max(SideViewMinWidth, _sideViewWidth));
            _appliedSideViewWidth = side;
            if (SideViewColumn.Width.Value != side) SideViewColumn.Width = new GridLength(side);
        }

        if (rightOpen)
        {
            var available = total - SideBarWidth - side - sideSplitter - SplitterWidth - EditorColumnMinWidthBesidePanel;
            var panel = Math.Clamp(available, GraftPanelMinWidth, Math.Max(GraftPanelMinWidth, _graftPanelWidth));
            _appliedGraftPanelWidth = panel;
            if (GraftPanelColumn.Width.Value != panel) GraftPanelColumn.Width = new GridLength(panel);
        }
    }

    /// <summary>
    /// 利用者がスプリッタ（ドラッグ・矢印キー）で変えた列の幅・行の高さを、記憶する寸法へ取り込む。
    ///
    /// 開閉や配置の変化を受けた時点で呼んでも取りこぼさないよう、ViewModelの状態は見ない。以前の高さは
    /// 「展開中なら行の実寸を読む」で記憶していたが、折りたたみの通知が届くときには IsGraftPanelOpen が
    /// もう false で何も読まれず、ドラッグした高さが折りたたむと失われていた。
    /// 行・列がこちらの入れた値のまま（折りたたみ中のAutoや、別の配置で畳んだ0を含む）なら何もしない。
    /// </summary>
    private void AdoptUserPaneSizes()
    {
        Adopt(SideViewColumn.Width, ref _appliedSideViewWidth, ref _sideViewWidth);
        Adopt(GraftPanelColumn.Width, ref _appliedGraftPanelWidth, ref _graftPanelWidth);
        Adopt(GraftPanelRow.Height, ref _appliedGraftPanelHeight, ref _graftPanelHeight);

        static void Adopt(GridLength current, ref double applied, ref double remembered)
        {
            if (!double.IsNaN(applied) && current.IsAbsolute && current.Value > 0
                && Math.Abs(current.Value - applied) > 0.5)
            {
                remembered = applied = current.Value;
            }
        }
    }

    /// <summary>折りたたみ・配置切替・サイドビューの開閉に合わせて、View側の状態を再適用する。</summary>
    private void OnShellViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.IsSideViewCollapsed):
                ApplySideViewState();
                break;
            case nameof(ShellViewModel.IsGraftPanelOpen):
            case nameof(ShellViewModel.GraftPanelPlacement):
                ApplyGraftPanelState();
                break;
        }
    }

    /// <summary>
    /// 仕様書9.6/3.2: 終了時にウィンドウ位置・サイズ・最大化・ペイン寸法を保存する。
    /// 課題2: CloseBehaviorが"tray"、トレイが実際に機能する環境、かつ強制終了経路
    /// （IsForceClosing）でない場合は、閉じる代わりに隠すだけにしてプロセスを残す。
    /// トレイが使えない環境では"tray"が設定されていても無視して通常どおり終了する
    /// （仕様書2.3の縮退。設定画面側でも選べないようにするが、手動でsettings.jsonを
    /// 書き換えた場合や環境が変わった場合に備え、ここでも二重に守る）。
    /// </summary>
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        // 更新の準備（ダウンロードから適用する役の起動まで）の最中は閉じさせない。
        if (IsUpdateInstalling?.Invoke() == true)
        {
            e.Cancel = true;
            return;
        }

        if (_closeBehavior == "tray" && IsTraySupported && !IsForceClosing)
        {
            e.Cancel = true;
            Hide();
            // 課題1: 「終了できない」「勝手に落ちた」という報告の中には、実際にはこの
            // 常駐設定によって意図どおり隠れているだけのものが混ざりうる。終了ログが
            // 一切残らないという診断上の欠陥を防ぐため、隠しただけの場合も記録しておく。
            Logger?.Info("shutdown", "×で閉じましたが、タスクトレイに常駐する設定のため終了せず非表示にしました。");
            return;
        }

        // 閉じる前の確認（C2）。×ボタンもトレイメニューの「終了」も、ここで確認を挟む。
        // 以前は未保存の編集が確認なしに消えていた（仕様書は「終了する際は保存確認」としている）。
        // 確認は非同期（ダイアログ・適用の完了待ち）なので、いったん閉じるのを取り消して
        // 済んでから閉じ直す。確認の要らない（未保存も適用の実行中も無い）ときは、
        // 取り消さずそのまま続けるため、従来の同期的な閉じ方は変わらない。
        // トレイに常駐する設定のときは上で隠して戻っているので、ここへは来ない（確認しない）。
        // Excel へ未反映のリボン・モジュールの確認も、同じ流れに乗せる（ShellViewModel.ConfirmVbaUnpushedBeforeExitAsync）。
        // 数え直し（ファイルを読む）は非同期なので、VBA プロジェクトがあるときは、いったん閉じるのを取り消して確認してから閉じ直す。
        // VBA プロジェクトが無い・機能が切れているときは、これまでどおり同期的に閉じる。
        if (!_closeConfirmed
            && (ViewModel.Graft.IsApplyInProgress || ViewModel.Graft.IsVbaWriting
                || ViewModel.Editor.UnsavedDocumentNames().Count > 0
                || ViewModel.MayHaveVbaUnpushed))
        {
            e.Cancel = true;
            if (!_closeCheckInProgress) _ = ConfirmThenCloseAsync();
            return;
        }

        // 指摘6: 非モーダル化したショートカット一覧・取扱説明書（Owner=thisで開いている）は、
        // Avaloniaの既定動作でもOwnerが閉じれば連動して閉じるが、上のトレイ分岐で「隠すだけ」を
        // 選んだ場合はここへ到達しない（＝子ウィンドウは開いたまま残る想定どおり）。実際に
        // ウィンドウを閉じる経路に限り、開いていれば確実に片付ける（Closedイベントで
        // _shortcutsWindow/_manualWindowの参照自体はnullへ戻る）。
        _shortcutsWindow?.Close();
        _manualWindow?.Close();

        // 課題1: 終了処理の開始と、どの経路から来たかを記録する。トレイメニューの「終了」は
        // StartupCoordinator.ForceExitがIsForceClosingを立ててからClose()を呼ぶため、
        // ×で閉じた場合と区別できる（多重起動検出による自動終了はウィンドウを一切作らない
        // 経路のため、ここではなくApp.OnFrameworkInitializationCompletedが別途記録する）。
        ShutdownStartedAt = DateTime.Now;
        var source = IsForceClosing ? "トレイメニューの終了" : "ウィンドウを閉じた";
        Logger?.Info("shutdown", $"終了処理を開始しました（経路: {source}）");

        var layout = ViewModel.Graft.Layout;
        layout.IsMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            layout.Left = Position.X;
            layout.Top = Position.Y;
            layout.Width = Width;
            layout.Height = Height;
        }
        // WindowState.Normalへ一度もならずに終了した場合（初回起動→最大化のまま終了等）は
        // Left/Topを更新しない。既定値はnull（未保存）のままなので、次回起動時は
        // ResolveWindowBoundsがプライマリモニタ中央へ補正する（バグ1: NaNのままSaveAsyncして
        // 例外になっていた不具合の修正）。

        // 利用者が決めた幅（画面に収めるために縮めた値ではない）と、下配置の高さを記憶する。
        AdoptUserPaneSizes();

        var paneLayout = ViewModel.Graft.GetCurrentPaneLayout();
        paneLayout.SideViewWidth = _sideViewWidth;
        paneLayout.GraftPanelHeight = _graftPanelHeight;
        paneLayout.GraftPanelWidth = _graftPanelWidth;
        paneLayout.GraftPanelPlacement = ShellViewModel.ToGraftPanelPlacementValue(ViewModel.GraftPanelPlacement);

        // 3章: 終了時点で選択中のプロジェクトのタブ構成・展開状態を取り込んでから保存する
        // （プロジェクト切替時にしか取り込まれず、最後に使っていたプロジェクトのタブが
        // 復元されない不具合の修正）。
        ViewModel.CaptureCurrentProjectState();

        // 課題1/課題2: 保存先が読み取り専用等で書き込みに失敗しても、Closingを完了させて
        // プロセスが確実に終了できるようにする（以前は例外を捕捉しておらず、ここで例外が
        // 飛ぶとOnClosingが完了せずウィンドウが閉じない・終了できない恐れがあった）。
        // 成功・失敗のいずれもログへ残し、異常終了時は原因調査の手がかりにする。
        try
        {
            ViewModel.Graft.SaveLayoutAsync().GetAwaiter().GetResult();
            Logger?.Info("shutdown", "レイアウト・タブ構成の保存に成功しました");
        }
        catch (Exception ex)
        {
            Logger?.Error("shutdown", $"レイアウト・タブ構成の保存に失敗しました: {ex}");
        }
    }

    private bool _closeConfirmed;

    /// <summary>更新の準備中かを調べる口（StartupCoordinator が設定する）。</summary>
    public Func<bool>? IsUpdateInstalling { get; set; }

    /// <summary>
    /// 更新のために終了する。適用する役が引き受けたあとで呼ぶ。未保存の確認はダウンロードの前に
    /// 済んでいるので繰り返さず、トレイへ隠さずに、通常の終了の後始末（配置やタブの保存）を通す。
    /// </summary>
    public void CloseForUpdate()
    {
        // 先に子の画面を閉じる。子が「閉じる」を取り消すと本体の Close() も取り消される。設定画面は
        // 保留中の保存を確定してから閉じ直すため必ず一度取り消すので、確定済みとして閉じさせる
        // （手動の「今すぐ確認」は設定画面の中にあるので、開いたままここへ来る）。
        foreach (var child in OwnedWindows.ToArray())
        {
            if (child is SettingsWindow settings) settings.CloseForUpdate();
            else child.Close();
        }

        var closed = false;
        void OnClosedForUpdate(object? sender, EventArgs e) => closed = true;
        Closed += OnClosedForUpdate;

        _closeConfirmed = true;
        IsForceClosing = true;
        Close();

        Closed -= OnClosedForUpdate;
        if (!closed)
        {
            // 閉じられなかったら元に戻す。残すと、以後の×が未保存の確認を通らず、編集を黙って失う。
            _closeConfirmed = false;
            IsForceClosing = false;
            Logger?.Warn("shutdown", "更新のために終了できませんでした。");
        }
    }
    private bool _closeCheckInProgress;

    /// <summary>
    /// 閉じる操作の確認（C2）。適用の実行中なら終わるまで待ち（書き込みの途中でプロセスが
    /// 終わると履歴とファイルが食い違う）、そのあと未保存の編集を確認する。キャンセルや保存失敗なら
    /// 閉じない。トレイメニューの「終了」で立った <see cref="IsForceClosing"/> も、キャンセル時は
    /// 戻す（残すと、次の×でトレイへ隠れずに終了してしまう）。
    /// </summary>
    private async Task ConfirmThenCloseAsync()
    {
        _closeCheckInProgress = true;
        var proceed = false;
        try
        {
            // Excel へ書いている最中（取り消し・復元の後の反映、手動の反映など。適用ではない）も待つ（不具合 9）。
            // 書き込みの途中（消したあと・書く前）でプロセスが終わると、Excel 側のモジュールが空のまま残る。
            // 待ち時間は有限（COM の呼び出しには時間切れがある。仕様 5.3）。
            while (ViewModel.Graft.IsApplyInProgress || ViewModel.Graft.IsVbaWriting) await Task.Delay(100).ConfigureAwait(true);
            proceed = await ViewModel.Editor.ConfirmSaveBeforeExitAsync().ConfigureAwait(true);

            // 未保存の確認のあとで見る（保存するとミラーが変わり、未反映が増えることがあるため）。
            if (proceed) proceed = await ViewModel.ConfirmVbaUnpushedBeforeExitAsync().ConfigureAwait(true);
        }
        finally
        {
            _closeCheckInProgress = false;
        }

        if (!proceed)
        {
            IsForceClosing = false;
            return;
        }

        _closeConfirmed = true;
        Close();
    }

    /// <summary>layout.json が壊れていた場合等にGridLengthが受け付けない値（NaN・0以下）を弾く。</summary>
    private static double SafeLength(double value, double fallback)
        => double.IsFinite(value) && value > 0 ? value : fallback;
}
