using System.ComponentModel;
using System.IO;
using System.Windows.Input;
using Graft.Core;
using Graft.Features;
using Graft.Platform;

namespace Graft.ViewModels;

/// <summary>サイドビューの種別（仕様書9.2）。エクスプローラ・検索はフェーズE2/E3で実体を持つ。</summary>
public enum SideViewKind
{
    Explorer,
    Project,
    History,
    Search,
}

/// <summary>
/// 接ぎ木パネルの配置（利用者からの改善要望: コードの下だけでなく右にも置けるようにする）。
/// 既定は<see cref="Bottom"/>（従来どおりコードの下、2列＋下段）。<see cref="Right"/>は
/// サイドバー｜エディタ｜接ぎ木パネルの3列になる。切替はGraftPanel.axamlのヘッダーボタン
/// （ShellViewModel.ToggleGraftPanelPlacementCommand）で行う。
/// </summary>
public enum GraftPanelPlacementKind
{
    Bottom,
    Right,
}

/// <summary>
/// 新シェルレイアウト（サイドバー＋エディタ中央＋接ぎ木パネル下部、仕様書9.2）を統括する
/// ViewModel。既存の <see cref="MainViewModel"/> の全機能をそのまま内包し（<see cref="Graft"/>）、
/// これにエディタペイン（<see cref="Editor"/>）とサイドビュー・接ぎ木パネルの開閉状態を
/// 追加する。依存はすべてコンストラクタ引数で受け取り、生成は起動処理担当（StartupCoordinator）
/// が手動で行う（附録A.3・DIコンテナ禁止）。
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly IDialogService _dialogs;
    private readonly Graft.Infra.Settings _settings;
    private readonly IUiServices _ui;
    // v1.0.7実機不具合対応: プロジェクト切替時の環境要約ログ（EnvironmentSummaryLogger）が
    // データ保存先（ポータブル／ユーザーフォルダ）を判定するために必要。
    private readonly Graft.Infra.AppPaths _appPaths;

    private SideViewKind _selectedSideView = SideViewKind.Project;
    private bool _isSideViewCollapsed;
    private bool _isGraftPanelOpen;
    private GraftPanelPlacementKind _graftPanelPlacement = GraftPanelPlacementKind.Bottom;
    private string? _currentProjectId;

    /// <summary>
    /// 一覧から削除された Id の集合。<see cref="OnProjectRemoved"/>で加え、同じ Id のプロジェクトが
    /// 改めて選ばれたとき（<see cref="OnProjectSelected"/>の冒頭）に外す。
    /// 画面の記憶（layout の projectPaneWidths）を「作り直さない」ための守りで、詳しくは
    /// <see cref="OnProjectRemoved"/>のコメント参照。
    /// </summary>
    private readonly HashSet<string> _removedProjectIds = new(StringComparer.Ordinal);
    private bool _isProjectSwitchBusy;

    public ShellViewModel(
        Graft.Infra.AppPaths appPaths, MainViewModel graft, EditorPaneViewModel editor, IDialogService dialogs,
        Graft.Infra.Settings settings, IUiServices ui)
    {
        Graft = graft ?? throw new ArgumentNullException(nameof(graft));
        Editor = editor ?? throw new ArgumentNullException(nameof(editor));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _appPaths = appPaths ?? throw new ArgumentNullException(nameof(appPaths));
        Explorer = new ExplorerViewModel(appPaths, Editor, _dialogs, settings, ui);
        // A: 検索結果の右クリックメニュー「パスをコピー」がテストから差し替えられるよう、
        // 既存のクリップボード窓口（_ui.Clipboard）をそのまま渡す。
        Search = new SearchViewModel(new Graft.Features.CrossFileSearchEngine(), _dialogs, _ui.Clipboard);
        Search.JumpRequested += OnSearchJumpRequested;
        // 「パスをコピー」「相対パスをコピー」を、プロジェクト一覧と同じ数秒で消える通知で伝える。
        Explorer.Notify = text => Graft.Notice.Show(text);
        Search.Notify = text => Graft.Notice.Show(text);
        Editor.Notify = text => Graft.Notice.Show(text);
        // Excel VBA 連携（仕様書_VBA連携 7.6）: エディタ本文の右クリック「VBE でこの行を開く」。
        Editor.CanShowInVbe = Graft.ProjectPane.CanShowInVbe;
        Editor.ShowInVbeAsync = Graft.ProjectPane.ShowInVbeAsync;
        // Excel VBA 連携の保存時の自動反映（仕様書_ブックの情報と依頼の観点 8.2）: 保存の通知（TabSaved）を購読するだけで、
        // 保存の経路・DocumentSession には触れない。VBA でない・オフのプロジェクトでは、ハンドラは最初の判定で戻る。
        Graft.AttachVbaSaveSync(Editor);
        QuickOpen = new QuickOpenViewModel();
        QuickOpen.FileOpenRequested += OnQuickOpenFileRequested;
        _settings = settings;

        Graft.PropertyChanged += OnGraftPropertyChanged;
        Graft.ProjectPane.SwitchGuardAsync = ConfirmProjectSwitchAsync;
        Graft.ProjectPane.ProjectSelected += OnProjectSelected;
        // プロジェクトペイン改善（要望2）: プロジェクト名のダブルクリックでサイドビューを
        // エクスプローラへ切り替える（折りたたまれていれば展開も行う。SelectSideView参照）。
        Graft.ProjectPane.ProjectActivated += (_, _) => ShowSideView(SideViewKind.Explorer);
        // プロジェクトペイン改善（要望1）: 削除等でプロジェクトが1件も無くなった場合、
        // エディタ・エクスプローラ・検索・クイックオープンを「プロジェクト未選択」の状態へ戻す。
        Graft.ProjectPane.SelectionCleared += OnProjectSelectionCleared;
        Graft.ProjectPane.ProjectRemoved += OnProjectRemoved;
        Graft.Diff.JumpRequested += OnDiffJumpRequested; // 4.8: diff表示の行をダブルクリックしたときのジャンプ。
        Graft.HistoryDiff.JumpRequested += OnDiffJumpRequested; // 修正1: 履歴差分タブでも同じジャンプ処理を再利用する。
        Graft.HistoryDiffChanged += OnHistoryDiffChanged; // 修正1: 履歴差分タブの開閉。
        Graft.HistoryDiff.OpenFileRequested += OnHistoryDiffOpenFileRequested; // 履歴差分タブの「ファイルを開く」。
        // 機能改善: エディタ本文・差分表示（通常＋履歴）いずれかでのCtrl+マウスホイールに
        // よるフォントサイズ確定を1つのイベントへ集約し、StartupCoordinatorへ伝える
        // （そこから常駐のSettingsViewModel経由で永続化・全画面への同期を行う）。
        Editor.FontSizeChangeCommitted += (_, size) => EditorFontSizeChangeRequested?.Invoke(this, size);
        Graft.Diff.FontSizeChangeCommitted += (_, size) => EditorFontSizeChangeRequested?.Invoke(this, size);
        Graft.HistoryDiff.FontSizeChangeCommitted += (_, size) => EditorFontSizeChangeRequested?.Invoke(this, size);
        // 機能改善（差分の左右並列表示）: FontSizeChangeCommittedと同じ経路で、diff表示ヘッダーでの
        // 並列／統合表示の切り替えを設定へ永続化する（StartupCoordinator.ApplyLiveSettingsChange参照）。
        Graft.Diff.SideBySideChangeCommitted += (_, v) => DiffSideBySideChangeRequested?.Invoke(this, v);
        Graft.HistoryDiff.SideBySideChangeCommitted += (_, v) => DiffSideBySideChangeRequested?.Invoke(this, v);
        Editor.HistoryDiffTabClosed += OnHistoryDiffTabClosed; // 修正1: タブの×で閉じたら履歴側の選択も解除する。
        // ファイル単位の変更履歴: エクスプローラの右クリック「このファイルの変更履歴」を、
        // 履歴ペイン（Graft.History）の絞り込みと連動させる。ExplorerViewModelはHistoryPane
        // ViewModelを知らないため、両方を知るこのクラスが橋渡しする（ProjectActivated等と同じ構造）。
        Explorer.ShowFileHistoryRequested += OnShowFileHistoryRequested;
        // 「AIに渡すファイルに追加」（エクスプローラ・エディタのタブ・検索結果の右クリックメニュー）。
        // 3画面はMainViewModelを知らないため、対象の相対パスの通知をここで受けて橋渡しする。
        Explorer.AddToContextRequested += OnAddToContextRequested;
        Editor.AddToContextRequested += OnAddToContextRequested;
        Search.AddToContextRequested += OnAddToContextRequested;
        Graft.BeforeApplyAsync = EnsureTargetsSavedAsync; // 4.8: ドライラン開始前の未保存確認。
        Graft.BeforeVbaPullAsync = EnsureVbaPullTargetsSavedAsync; // VBA 連携: Excel からの取込前の未保存確認（ShellViewModel.Vba.cs）。
        Graft.BeforeVbaRestoreAsync = EnsureVbaRestoreTargetsSavedAsync; // VBA 連携: 控えをミラーへ戻す前の未保存確認（同上）。
        Graft.BeforeVbaRibbonRewriteAsync = EnsureVbaRibbonTargetsSavedAsync; // リボンをブックへ書き換える前の未保存確認（同上）。
        Graft.AfterApplyAsync = files => Editor.ReloadIfOpenAsync(files); // 4.8: 適用後の自動再読込。
        WireStatusBarWarningSources(); // ShellViewModel.StatusBarWarning.cs参照。

        SelectSideViewCommand = new RelayCommand<SideViewKind>(SelectSideView);
        ShowSideViewCommand = new RelayCommand<SideViewKind>(kind => ShowSideView(kind));
        ToggleGraftPanelCommand = new RelayCommand(() => IsGraftPanelOpen = !IsGraftPanelOpen);
        ToggleGraftPanelPlacementCommand = new RelayCommand(() => GraftPanelPlacement =
            GraftPanelPlacement == GraftPanelPlacementKind.Bottom ? GraftPanelPlacementKind.Right : GraftPanelPlacementKind.Bottom);
        // B: 接ぎ木パネルのブロック右クリックメニュー「対象ファイルを開く」。フォルダ作成
        // （EntryOperation.Mkdir）は開く対象が「ファイル」ではないため無効化する。プロジェクト
        // 未選択（OpenBlockInEditor内部で参照するRoot）のときも実行しても何も起きないため
        // 併せて無効化する。
        OpenBlockInEditorCommand = new RelayCommand<BlockItemViewModel>(
            block => OpenBlockInEditor(block),
            block => block is not null && block.Plan.Operation != EntryOperation.Mkdir
                && Graft.ProjectPane.SelectedItem is not null);
        ToggleQuickOpenCommand = new RelayCommand(() => _ = ToggleQuickOpenAsync());
        // ヘルプメニューは標準のMenuFlyout（ShellWindow.axaml）なので、項目を選ぶと
        // Avalonia側が自動でメニューを閉じる。ここでは要求を伝えるだけでよい。
        OpenShortcutsCommand = new RelayCommand(() => RequestOpenShortcuts?.Invoke(this, EventArgs.Empty));
        OpenManualCommand = new RelayCommand(() => RequestOpenManual?.Invoke(this, EventArgs.Empty));
        // 画面上のチュートリアル（コーチマーク）: ヘルプメニュー「使い方を学ぶ」・コマンドパレットの
        // 両方から、いつでも再実行できるようにする。実体（ShellWindow.Tutorial.cs）はControlの
        // 座標計算等Avalonia固有の知識を要するためView側の責務とし、ここではイベントで要求するだけに
        // 留める（RequestOpenManual/RequestOpenShortcutsと同じ「Viewへ委譲する」設計）。
        StartTutorialCommand = new RelayCommand(() => RequestStartTutorial?.Invoke(this, EventArgs.Empty));
        AnalyzeClipboardPatchCommand = new RelayCommand(AnalyzeClipboardPatch); // ShellViewModel.ClipboardWatch.cs参照。
        // コマンドパレットの一覧に載せるため、InitializeCommandPalette より前に作る。
        ToggleClipboardWatchPauseCommand = new RelayCommand(ToggleClipboardWatchPause); // 機能改善2・ShellViewModel.ClipboardWatch.cs参照。
        InitializeCommandPalette(); // コマンドパレット（Ctrl+Shift+P）。ShellViewModel.CommandPalette.cs参照。
        InitializeAppliedChangeNavigation(); // 適用した変更を開く・見る導線（ShellViewModel.AppliedChangeNavigation.cs）。
        InitializeGraftPanelContextMenuCommands(); // B: 接ぎ木パネルのブロック右クリックメニュー（ShellViewModel.GraftPanelContextMenu.cs）。
        InitializeUpdateNotice(); // 確認なしの自動更新の通知（ステータスバー）。ShellViewModel.UpdateNotice.cs参照。
        InitializeVbaUnpushed(); // Excel へ未反映の常時表示・エクスプローラーの印（ShellViewModel.VbaUnpushed.cs）。
    }

    private void OnAddToContextRequested(object? sender, string relativePath)
        => _ = SafeHandler.RunAsync("AIに渡すファイルへの追加", () => Graft.AddFilesToContextAsync(new[] { relativePath }));

    /// <summary>UIフレームワーク固有の機能。ウィンドウ位置の復元などでViewから参照する。</summary>
    public IUiServices Ui => _ui;

    /// <summary>保持している破棄が必要な資源（ファイル監視）を解放する。</summary>
    public void Dispose()
    {
        Graft.DetachVbaSaveSync(Editor);
        Explorer.Dispose();
    }

    /// <summary>既存機能一式（プロジェクト・履歴・接ぎ木・キュー・プロンプト等）。</summary>
    public MainViewModel Graft { get; }

    /// <summary>エディタタブ領域（他担当実装、仕様書4章）。</summary>
    public EditorPaneViewModel Editor { get; }

    /// <summary>エクスプローラビュー（仕様書4.2。ツリー表示・操作・監視反映を担う）。</summary>
    public ExplorerViewModel Explorer { get; }

    /// <summary>ファイル横断検索ビュー（仕様書4.4）。</summary>
    public SearchViewModel Search { get; }

    /// <summary>クイックオープン（Ctrl+P、ファイル名あいまい検索）。</summary>
    public QuickOpenViewModel QuickOpen { get; }

    /// <summary>現在表示中のサイドビュー。</summary>
    public SideViewKind SelectedSideView
    {
        get => _selectedSideView;
        private set => SetProperty(ref _selectedSideView, value, NotifyActiveSideViewChanged);
    }

    /// <summary>サイドビューが折りたたまれているかどうか（同じアイコンの再クリックで切替）。</summary>
    public bool IsSideViewCollapsed
    {
        get => _isSideViewCollapsed;
        private set => SetProperty(ref _isSideViewCollapsed, value, NotifyActiveSideViewChanged);
    }

    /// <summary>
    /// サイドバーのアイコンを選択状態（背景を強調）にするかどうか（9.2）。折りたたみ中は
    /// どのアイコンも選択状態にしない。
    /// 「表示中のビューであること」と「折りたたまれていないこと」の2条件の組み合わせのため、
    /// UI側で条件を組み立てるとWPFのMultiDataTriggerのようなUIフレームワーク固有の
    /// 仕組みに頼ることになる。ViewModel側で解決してboolとして公開する。
    /// </summary>
    public bool IsExplorerActive => IsSideViewActive(SideViewKind.Explorer);

    /// <inheritdoc cref="IsExplorerActive"/>
    public bool IsProjectActive => IsSideViewActive(SideViewKind.Project);

    /// <inheritdoc cref="IsExplorerActive"/>
    public bool IsHistoryActive => IsSideViewActive(SideViewKind.History);

    /// <inheritdoc cref="IsExplorerActive"/>
    public bool IsSearchActive => IsSideViewActive(SideViewKind.Search);

    /// <summary>
    /// <see cref="OnProjectSelected"/>（プロジェクトの切り替え本体）が実行中かどうか。
    /// コマンドバーのプロジェクト選択ComboBoxのホイール操作（利用者からの要望。
    /// ShellWindow.ProjectComboBox.cs参照）が、前の切り替えが終わらないうちに次々と
    /// SelectedIndexを進めてしまわないようにするための目印として公開する。切り替え1件は
    /// Editor.CloseAllAsync（未保存の確認ダイアログを含みうる）等の重い処理を伴うため、
    /// ホイールの1回転で数十件分キューされる事故を防ぐ（連続切り替え対策）。
    /// <para>
    /// 点検指摘A-2の対応で、待機表示の目印としても使うようになった。ShellWindow.axamlの
    /// ProjectSwitchProgressBar（本体行の上端に重ねた高さ2pxの不確定プログレスバー）が
    /// このプロパティへ直接バインドしている。従来は上記のホイールガード専用で、どの
    /// .axamlにもバインドされておらず、SMB越しで数秒かかる切り替えが完全な無表示だった。
    /// </para>
    /// </summary>
    public bool IsProjectSwitchBusy
    {
        get => _isProjectSwitchBusy;
        private set => SetProperty(ref _isProjectSwitchBusy, value);
    }

    /// <summary>接ぎ木パネルが展開されているかどうか。通常時はfalse（折りたたみ）。</summary>
    public bool IsGraftPanelOpen
    {
        get => _isGraftPanelOpen;
        set => SetProperty(ref _isGraftPanelOpen, value);
    }

    /// <summary>
    /// 接ぎ木パネルの配置（下／右）。既定は<see cref="GraftPanelPlacementKind.Bottom"/>。
    /// 実際のGrid行・列の付け替えはShellWindow.axaml.csが担う（Viewは1インスタンスのまま
    /// Grid.Row/Grid.Columnだけ動かすため、このプロパティ自体はUIフレームワークを知らない）。
    /// </summary>
    public GraftPanelPlacementKind GraftPanelPlacement
    {
        get => _graftPanelPlacement;
        set => SetProperty(ref _graftPanelPlacement, value, NotifyGraftPanelPlacementChanged);
    }

    /// <summary>
    /// GraftPanel.axamlのヘッダーアイコン出し分け用。「右配置かどうか」をbool一つで持たせ、
    /// XAML側でMultiDataTrigger相当の分岐を組まずに済むようにする（IsExplorerActive等と同じ考え方）。
    /// </summary>
    public bool IsGraftPanelPlacementRight => GraftPanelPlacement == GraftPanelPlacementKind.Right;

    private void NotifyGraftPanelPlacementChanged() => OnPropertyChanged(nameof(IsGraftPanelPlacementRight));

    /// <summary>
    /// ProjectPaneLayout.GraftPanelPlacement（文字列）をenumへ変換する。後方互換のため、
    /// 未知の値・null（新キーの無い既存layout.jsonを読んだ場合を含む）は既定の下配置として扱う。
    /// </summary>
    public static GraftPanelPlacementKind ParseGraftPanelPlacement(string? value)
        => value == "right" ? GraftPanelPlacementKind.Right : GraftPanelPlacementKind.Bottom;

    /// <summary><see cref="ParseGraftPanelPlacement"/>の逆変換。layout.jsonへ書き戻す文字列を返す。</summary>
    public static string ToGraftPanelPlacementValue(GraftPanelPlacementKind placement)
        => placement == GraftPanelPlacementKind.Right ? "right" : "bottom";

    /// <summary>サイドバーのアイコンクリック（CommandParameterに<see cref="SideViewKind"/>）。</summary>
    public ICommand SelectSideViewCommand { get; }

    /// <summary>コマンドパレット等の「開く」操作（表示してフォーカスを移す。畳まない）。<see cref="ShowSideView"/>参照。</summary>
    public ICommand ShowSideViewCommand { get; }

    /// <summary>Ctrl+J・接ぎ木パネルのヘッダーボタン。</summary>
    public ICommand ToggleGraftPanelCommand { get; }

    /// <summary>接ぎ木パネルのヘッダーの配置切替ボタン。下配置と右配置を1クリックで切り替える。</summary>
    public ICommand ToggleGraftPanelPlacementCommand { get; }

    /// <summary>4.8: ブロック一覧の「エディタで開く」。マッチ位置をエディタで開く。</summary>
    public ICommand OpenBlockInEditorCommand { get; }

    /// <summary>Ctrl+P。クイックオープンオーバーレイの開閉（トグル）。</summary>
    public ICommand ToggleQuickOpenCommand { get; }

    /// <summary>
    /// Ctrl+/・ツールバーの「?」メニュー「キーボードショートカット一覧」。
    /// キーボードショートカット一覧ウィンドウを開く。テキスト入力欄・エディタにフォーカスがある間は
    /// Ctrl+/がエディタの行コメント切り替えに使われるため（ShellWindow.Keyboard.cs）、
    /// そちらを優先しここは反応しない。
    /// </summary>
    public ICommand OpenShortcutsCommand { get; }

    /// <summary>
    /// 取扱説明書機能: F1・ツールバーの「?」メニュー「取扱説明書」。利用者向け取扱説明書
    /// ウィンドウを開く。F1はテキスト入力欄・エディタ内でも常に反応する（他の操作と衝突する
    /// キーではないため、9.5のような「エディタの標準操作を優先する」制約が無い）。
    /// </summary>
    public ICommand OpenManualCommand { get; }

    /// <summary>
    /// 画面上のチュートリアル（コーチマーク）を開始する。ツールバーの「?」メニュー
    /// 「使い方を学ぶ」・コマンドパレットの両方から、いつでも再実行できる。
    /// 初回起動ガイドの最終画面「使い方を学ぶ」もStartupCoordinator経由でこれと同じ経路
    /// （<see cref="RequestStartTutorial"/>ではなく<c>ShellWindow.StartTutorial()</c>を直接呼ぶ）を
    /// 使って開始する。実行中に呼んでも二重に始まらない（ShellWindow.Tutorial.cs参照）。
    /// </summary>
    public ICommand StartTutorialCommand { get; }

    /// <summary>
    /// 4.4: 検索ビューを表示したとき（サイドバーの虫眼鏡アイコン・Ctrl+Shift+Fのいずれも
    /// <see cref="SelectSideView"/>を経由するため、ここで一括して発火する）、検索テキストボックスへ
    /// フォーカスするようViewへ要求する。
    /// </summary>
    public event EventHandler? RequestFocusSearchView;

    /// <summary>ショートカット一覧ウィンドウを開くタイミングの通知。View側（ShellWindow）が購読する。</summary>
    public event EventHandler? RequestOpenShortcuts;

    /// <summary>取扱説明書ウィンドウを開くタイミングの通知。View側（ShellWindow）が購読する。</summary>
    public event EventHandler? RequestOpenManual;

    /// <summary>
    /// 画面上のチュートリアル（コーチマーク）を開始するタイミングの通知。View側（ShellWindow）が
    /// 購読し、実際のコントロールを指すオーバーレイ制御（ShellWindow.Tutorial.cs）を開始する。
    /// </summary>
    public event EventHandler? RequestStartTutorial;

    /// <summary>
    /// 機能改善: エディタ本文・差分表示（通常＋履歴）のいずれかでCtrl+マウスホイールにより
    /// フォントサイズが確定した（ドラッグ中の連続変化ではなく、1回のホイール操作の結果）ことの
    /// 通知。StartupCoordinatorが購読し、常駐のSettingsViewModel経由で設定への永続化
    /// （デバウンス保存）を行う。
    /// </summary>
    public event EventHandler<double>? EditorFontSizeChangeRequested;

    /// <summary>
    /// 機能改善（差分の左右並列表示）: diff表示（通常＋履歴）のいずれかで並列／統合表示の
    /// 切り替えが確定したことの通知。EditorFontSizeChangeRequestedと同じ経路でStartupCoordinatorが
    /// 購読し、常駐のSettingsViewModel経由で設定への永続化を行う。
    /// </summary>
    public event EventHandler<bool>? DiffSideBySideChangeRequested;

    /// <summary>
    /// 指摘4: 適用前プレビュー窓（<see cref="Views.ApplyPreviewWindow"/>）の「今後は表示しない」
    /// チェックボックスが確認されたことの通知。EditorFontSizeChangeRequestedと同じ経路で
    /// StartupCoordinatorが購読し、常駐のSettingsViewModel経由で設定
    /// （<see cref="Graft.Infra.Settings.ShowPreview"/>）への永続化を行う。ShellWindowは
    /// ApplyPreviewWindowを開いた張本人（OnApplyPreviewRequested）のため、Viewの都合
    /// （ウィンドウを閉じた後にチェック状態を読む）はそちらの責務とし、ここでは「確認された」
    /// という1回きりの通知だけを扱う（値は常にfalse固定のためbool等のペイロードは持たない）。
    /// </summary>
    public event EventHandler? ApplyPreviewDisableRequested;

    /// <summary>ShellWindow.OnApplyPreviewRequestedから、チェックが入っていたときにだけ呼ぶ。</summary>
    public void NotifyApplyPreviewDisableRequested() => ApplyPreviewDisableRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// サイドビューを表示して、そこへフォーカスを移すことの要求。View（ShellWindow）が購読して
    /// 各ビューの入力先（検索欄・ファイルツリー・一覧）へフォーカスする。
    /// </summary>
    public event EventHandler<SideViewKind>? RequestFocusSideView;

    /// <summary>
    /// 「開く」操作（ツールバーの「履歴」、Ctrl+Shift+H／E／F、コマンドパレットの各ビュー、
    /// 適用後の「変更を見る」等）の挙動。そのビューを表示して、そこへフォーカスを移す。
    ///
    /// 【なぜ <see cref="SelectSideView"/> と分けたか】 以前はこれらも <see cref="SelectSideView"/>
    /// （サイドバーのアイコンの再クリックで畳む）を通っていたため、すでにそのビューが表示中だと
    /// サイドビューごと畳んでしまった。「開く」と言われて閉じるのは意味が逆で、キーを押した利用者には
    /// 不具合に見えた。畳むのはサイドバーのアイコンをもう一度押したときだけにする。
    /// </summary>
    /// <param name="focus">falseなら表示だけ行いフォーカスは動かさない（チュートリアル等、フォーカスを奪いたくない呼び出し用）。</param>
    public void ShowSideView(SideViewKind kind, bool focus = true)
    {
        SelectedSideView = kind;
        IsSideViewCollapsed = false;
        if (focus) RequestFocusSideView?.Invoke(this, kind);
    }

    /// <summary>
    /// 9.2: サイドバーのアイコンをクリックしたときの挙動。既に表示中のビューを
    /// 再クリックした場合はサイドビューを折りたたむ。それ以外は該当ビューへ切り替えて展開する。
    /// キーボード・コマンドパレット等の「開く」操作は <see cref="ShowSideView"/> を使う。
    /// </summary>
    public void SelectSideView(SideViewKind kind)
    {
        if (!IsSideViewCollapsed && SelectedSideView == kind)
        {
            IsSideViewCollapsed = true;
            return;
        }
        SelectedSideView = kind;
        IsSideViewCollapsed = false;
        if (kind == SideViewKind.Search) RequestFocusSearchView?.Invoke(this, EventArgs.Empty);
    }

    private bool IsSideViewActive(SideViewKind kind) => !IsSideViewCollapsed && SelectedSideView == kind;

    private void NotifyActiveSideViewChanged()
    {
        OnPropertyChanged(nameof(IsExplorerActive));
        OnPropertyChanged(nameof(IsProjectActive));
        OnPropertyChanged(nameof(IsHistoryActive));
        OnPropertyChanged(nameof(IsSearchActive));
    }

    /// <summary>
    /// 9.2: パッチ解析・履歴diffの表示が始まったら接ぎ木パネルを自動展開する。
    /// 9.2/4.8: ブロック選択の変化に連動して、選択ブロックの差分をエディタ領域のタブとして
    /// 開閉する（MainViewModelはDiffのLoad/Clearのみを行い、タブ化自体はここで配線する）。
    /// </summary>
    private void OnGraftPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.State) && Graft.State != CenterPaneState.Empty)
        {
            IsGraftPanelOpen = true;
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedBlock))
        {
            if (Graft.SelectedBlock is not null) Editor.ShowDiffTab(Graft.Diff);
            else Editor.CloseDiffTabIfOpen();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsDataDirectoryReadOnly))
        {
            // ShellViewModel.StatusBarWarning.cs参照。書き込み不可警告もステータスバーの
            // 統合警告表示の対象のため、変化をここから中継する。
            NotifyStatusBarWarningChanged();
        }
    }

    /// <summary>
    /// 修正1: <see cref="MainViewModel.HistoryDiff"/>の内容が変わるたびに、履歴差分タブを
    /// 開く／内容を更新する（HasFilesがtrue）か、閉じる（false。選択解除・タブの×で閉じた
    /// 直後の再クリア等）。HistoryDiffは選択のたびに同じインスタンスを使い回すため、この
    /// イベント経由でしか「今開くべきか」を知る手段が無い（OnGraftPropertyChangedの
    /// SelectedBlock分岐と同じ考え方）。
    /// </summary>
    private void OnHistoryDiffChanged(object? sender, EventArgs e)
    {
        if (Graft.HistoryDiff.HasFiles) Editor.ShowHistoryDiffTab(Graft.HistoryDiff);
        else Editor.CloseHistoryDiffTabIfOpen();
    }

    /// <summary>
    /// 修正1: 履歴差分タブがタブの×・Ctrl+W等で閉じられたら、履歴側の選択も解除する
    /// （「タブは無いのに履歴一覧では選択済みのまま」という状態の矛盾を防ぐ）。
    /// 既に選択解除済み（HistoryDiff.Clear経由でこのタブが閉じられた場合）はSelectedItemの
    /// setterが変化なしとして何もしないため、ここから無限にイベントが往復することは無い。
    /// </summary>
    private void OnHistoryDiffTabClosed(object? sender, EventArgs e) => Graft.History.SelectedItem = null;

    /// <summary>
    /// ファイル単位の変更履歴: エクスプローラの右クリックメニュー「このファイルの変更履歴」。
    /// 履歴ペインをそのファイルへ絞り込んだうえで、履歴ビューを開き一覧へフォーカスする
    /// （フォーカス移動自体はShellWindow.OnRequestFocusHistoryが担うView側の責務のため、
    /// ここではGraft.ShowHistoryCommand経由でその入口だけを呼ぶ）。
    ///
    /// Graft.ShowHistoryCommandをそのまま呼ばないのは、SelectSideView（サイドバーのアイコンを
    /// 再クリックすると折りたたむ、9.2のトグル仕様）に巻き込まれるとの実機確認による不具合修正:
    /// 既に履歴ビューを開いた状態でこのメニューを別のファイルへ実行すると「同じビューへの
    /// 再選択」と見なされ、絞り込みが更新される代わりにサイドビューごと折りたたまれてしまう。
    /// 既に履歴ビューが表示中（IsHistoryActive）ならこの呼び出しをスキップし、絞り込みの反映
    /// だけにとどめることで、意図せぬ折りたたみを避ける。
    /// </summary>
    private void OnShowFileHistoryRequested(object? sender, string relativePath)
    {
        Graft.History.ShowHistoryForFile(relativePath);
        Graft.ShowHistoryCommand.Execute(null);
    }

    /// <summary>4.8: diff表示の行をダブルクリックしたときのジャンプ。変更後の行番号を優先する。</summary>
    private async void OnDiffJumpRequested(object? sender, (string RelativePath, int Line) target)
        => await SafeHandler.RunAsync("差分からのジャンプ", () =>
            OpenProjectFileAsync(target.RelativePath, target.Line)).ConfigureAwait(true);

    /// <summary>
    /// プロジェクト内のファイル（ルートからの相対パス）をエディタのプレビュータブで開く。
    /// 接ぎ木パネルのブロックの「対象ファイルを開く」・diffの行ジャンプ・履歴差分タブの
    /// 「ファイルを開く」の3つが、同じこの経路を通る（開き方を揃えるため1か所に集約）。
    /// プロジェクト未選択のときは何もしない。
    /// </summary>
    private async Task OpenProjectFileAsync(string relativePath, int? line = null)
    {
        var root = Graft.ProjectPane.SelectedItem?.Project.Root;
        if (root is null) return;
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        await Editor.OpenFileAsync(fullPath, preview: true, line: line).ConfigureAwait(true);
    }

    /// <summary>4.8: ブロック一覧の「エディタで開く」。マッチ位置（無ければ先頭）をエディタで開く。</summary>
    private async void OpenBlockInEditor(BlockItemViewModel? block)
        => await SafeHandler.RunAsync("ブロックをエディタで開く", async () =>
        {
            if (block is null) return;
            await OpenProjectFileAsync(block.Plan.Path, FirstChangedLine(block.Plan.Diff)).ConfigureAwait(true);
        }).ConfigureAwait(true);

    // 変更後の行番号を優先し、無ければ変更前を使う（4.8のdiffジャンプと同じ考え方）。
    private static int? FirstChangedLine(DiffModel? diff)
    {
        if (diff is null) return null;
        foreach (var line in diff.Hunks.SelectMany(h => h.Lines))
        {
            if (line.Kind == DiffLineKind.Omitted) continue;
            if (line.NewLine is int n) return n;
            if (line.OldLine is int o) return o;
        }
        return null;
    }

    /// <summary>
    /// 4.8 適用前チェック: ドライラン開始時に対象ファイルの未保存編集を確認し、保存してから
    /// 続行する（破棄しての続行は不可）。ユーザーが保存を拒んだ場合はCancelledを返し中止させる。保存したときはSavedを返す。
    /// MainViewModel.BeforeApplyAsyncへ結ぶ。
    /// </summary>
    private async Task<TargetSaveOutcome> EnsureTargetsSavedAsync(IReadOnlyList<string> fullPaths)
    {
        var unsaved = Editor.FindUnsaved(fullPaths);
        if (unsaved.Count == 0) return TargetSaveOutcome.NothingToSave;

        var names = string.Join("、", unsaved.Select(Path.GetFileName));
        var proceed = await _dialogs.ConfirmAsync(
            "未保存の変更を保存します",
            $"適用対象のファイル（{names}）に未保存の変更があります。保存してから適用を続行します。よろしいですか？",
            "保存して適用")
            .ConfigureAwait(true);
        if (!proceed) return TargetSaveOutcome.Cancelled;

        var saved = await Editor.SaveFilesAsync(unsaved).ConfigureAwait(true);
        if (!saved.IsSuccess)
        {
            await _dialogs.ShowMessageAsync("保存に失敗しました", "ファイルの保存に失敗したため、適用を中止します。").ConfigureAwait(true);
            return TargetSaveOutcome.Cancelled;
        }
        return TargetSaveOutcome.Saved;
    }

    /// <summary>
    /// 3.1/3.2: プロジェクトが切り替わったら、まず切替前のプロジェクトのタブ構成・
    /// エクスプローラの展開状態をlayout.jsonへ記憶させたうえで、開いていたエディタタブを
    /// 閉じてエディタ・エクスプローラの対象プロジェクトを切り替え、新しいプロジェクトの
    /// タブ構成・展開状態を復元する。保存確認等はEditorPaneViewModel側の責務。
    /// </summary>
    /// <summary>
    /// 3章: アプリ終了時に呼び出し、現在選択中のプロジェクトのタブ構成・アクティブタブ・
    /// エクスプローラの展開状態をProjectPaneLayoutへ取り込む。プロジェクト未選択
    /// （_currentProjectIdがnull）の場合は何もしない。実際のlayout.jsonへの永続化は
    /// 呼び出し元（ShellWindow.OnClosing）のSaveLayoutAsyncが担う。
    /// </summary>
    public void CaptureCurrentProjectState()
    {
        if (_currentProjectId is { } projectId) CaptureProjectState(projectId);
    }

    /// <summary>横断検索の結果クリックで、該当ファイルの該当行をエディタで開く（仕様書4.4）。</summary>
    private async void OnSearchJumpRequested(object? sender, (string FullPath, int Line) target)
        => await SafeHandler.RunAsync("検索結果からのジャンプ", () =>
            Editor.OpenFileAsync(target.FullPath, preview: true, line: target.Line)).ConfigureAwait(true);

    /// <summary>クイックオープンでの確定（Enter・マウスクリック）。プレビュータブとして開く。</summary>
    private async void OnQuickOpenFileRequested(object? sender, string fullPath)
        => await SafeHandler.RunAsync("クイックオープンからのファイルを開く", () =>
            Editor.OpenFileAsync(fullPath, preview: true)).ConfigureAwait(true);

    /// <summary>
    /// Ctrl+P。プロジェクト未選択時は何もしない（QuickOpenViewModel.ToggleAsyncが判定する）。
    /// コマンドパレット（Ctrl+Shift+P）が開いていれば、同時に2つのオーバーレイが重なって
    /// 表示されないよう先に閉じる（ShellViewModel.CommandPalette.csのToggleCommandPaletteと対）。
    /// </summary>
    private async Task ToggleQuickOpenAsync()
    {
        if (CommandPalette.IsOpen) CommandPalette.Close();
        await QuickOpen.ToggleAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// <see cref="IsProjectSwitchBusy"/>をtry/finallyで囲むのは、途中で例外が飛んでも
    /// （SafeHandler.RunAsyncが捕捉した場合を含む）フラグが立ちっぱなしになって以後
    /// 一切ホイールで切り替えられなくなる、という詰み方を避けるため。
    /// </summary>
    /// <summary>
    /// プロジェクトを切り替える前の確認（C4）。切替前のタブ構成を記憶してから、開いているタブを
    /// すべて閉じる（未保存があれば保存／保存しない／キャンセルの確認が出る）。キャンセルされたら
    /// falseを返し、ProjectPaneViewModelが選択を元のプロジェクトへ戻して切り替えを中止する。
    /// 以前は<see cref="OnProjectSelected"/>の中でCloseAllAsyncの結果を見ておらず、
    /// 「キャンセル」しても切り替わっていた。
    /// タブ構成の記憶（CaptureProjectState）は、タブを閉じる前でなければ空になってしまうため、
    /// 閉じる処理と同じここで先に行う。
    /// </summary>
    private async Task<bool> ConfirmProjectSwitchAsync(Project next)
    {
        IsProjectSwitchBusy = true;
        try
        {
            var proceed = false;
            await SafeHandler.RunAsync("プロジェクトの切り替え", async () =>
            {
                if (_currentProjectId is { } previousId) CaptureProjectState(previousId);
                proceed = await Editor.CloseAllAsync().ConfigureAwait(true);
            }).ConfigureAwait(true);

            // キャンセルされて閉じきれなかったときは、タブが残っている。退避しておいた
            // 切替前のタブ構成は、いまの状態のままで正しいのでそのままにしておく。
            return proceed;
        }
        finally
        {
            IsProjectSwitchBusy = false;
        }
    }

    /// <summary>
    /// テスト専用の割り込み口。<see cref="OnProjectSelected"/>が、ツリーの読み込みを終えてから
    /// 画面の記憶の復元と<see cref="_currentProjectId"/>の更新に入る直前に待つ。
    /// 遅い CI（GitHub Actions の Linux）では、ツリーの読み込みが、直後に行う削除より長くかかって
    /// 「切り替えが終わる前に削除が済む」順になることがあり、手元（速い）では再現しない。
    /// その順をテストで確実に作るために、切り替えの完了を好きなだけ遅らせられるようにしてある。
    /// 本番のコードからは設定しない（常に null で、何も待たない）。
    /// </summary>
    internal Func<Project, Task>? AfterProjectTreeLoadedAsync { get; set; }

    private async void OnProjectSelected(object? sender, Project project)
    {
        // 【削除済みの印を外す場所はここ】 Id は Root のパスから決まるので、削除した場所を登録し直すと同じ Id の
        // プロジェクトが選ばれる。選び直された時点で、その Id はまた「生きている」ので、印を外して以後は普通に
        // 記憶する。外し忘れると、登録し直したプロジェクトのタブ構成が一生記憶されなくなる。
        // 削除のあとにこの Id の選択が始まることは無い（削除後の一覧には無いため、選べるのは再登録したときだけ）ので、
        // 「削除より遅れて終わる古い切り替え」の側を、ここで誤って生き返らせることは無い
        // （その古い切り替えは、削除より前にここを通り過ぎている）。
        _removedProjectIds.Remove(project.Id);

        IsProjectSwitchBusy = true;
        try
        {
            await SafeHandler.RunAsync("プロジェクトの切り替え", async () =>
            {
                // 切替前のタブ構成の記憶と、開いているタブの全閉じ（未保存の確認を含む）は、
                // 切り替えの前にConfirmProjectSwitchAsyncで済んでいる。ここでの呼び出しは、
                // 確認を経ない最初の選択でも取りこぼさないための保険で、閉じるタブが
                // 無ければ何も起きない（タブ構成の記憶を重ねて行うと、閉じ終えた空の状態で
                // 上書きしてしまうので、ここでは行わない）。
                await Editor.CloseAllAsync().ConfigureAwait(true);
                Editor.SetProject(project.Root);

                // 横断検索・クイックオープンへの文脈の受け渡しは、参照を持たせるだけの
                // 同期処理である。一方 Explorer.SetProjectAsync はツリーの作り直しと
                // ファイル監視の張り直しを伴い、ディレクトリ列挙をスレッドプールへ逃がした
                // （FileTreeService.ListChildrenAsyncのコメント参照）ことで、確実に一度は
                // 中断するようになった。
                // 順序をこのままにしておくと、切り替えを始めてから検索・クイックオープンが
                // 新しいプロジェクトを知るまでの間に隙間ができ、その隙間に Ctrl+P を押すと
                // 「プロジェクト未選択」とみなされて何も起きない（自動テストで実際に再現した）。
                // 安い代入を先に済ませ、時間のかかるツリーの読み込みを後ろへ回す。
                Search.SetContext(project, _settings);
                QuickOpen.SetContext(project, _settings);
                await Explorer.SetProjectAsync(project).ConfigureAwait(true);
                RefreshVbaUnpushed(); // 新しいツリーへ、未反映の印（VBA プロジェクト）を付ける。

                // テスト専用の割り込み口（<see cref="AfterProjectTreeLoadedAsync"/>）。本番では null。
                if (AfterProjectTreeLoadedAsync is { } gate) await gate(project).ConfigureAwait(true);


                // 【順序に頼らない守り】 ここまで（特に Explorer.SetProjectAsync）は時間がかかり、遅い CI では
                // 切り替えの途中で、同じプロジェクトの削除が済んでしまうことがある。削除済みなら、
                // 画面の記憶を復元して項目を作り直すことも、_currentProjectId を消した Id へ戻すことも
                // してはいけない（戻すと、次の切り替えの CaptureProjectState が消した項目を空で作り直す）。
                if (_removedProjectIds.Contains(project.Id)) return;

                await RestoreProjectStateAsync(project).ConfigureAwait(true);

                // 復元の最中（ファイルを開く待ち）にも削除されうるので、代入の直前でもう一度見る。
                if (_removedProjectIds.Contains(project.Id)) return;
                _currentProjectId = project.Id;

                // v1.0.7実機不具合対応: プロジェクト切替のたびに環境要約をログへ残す
                // （起動直後の自動選択もこの経路を通るため、そこも含めて記録される）。
                // 設定はGraft.CurrentSettings（常に最新、UpdateSettings参照）から読む。
                // exeのフォルダは、このViewModelがexeDirectoryを個別に受け取っていないため
                // AppContext.BaseDirectoryを直接参照する（本番の実行ファイルの場所そのもの）。
                Infra.EnvironmentSummaryLogger.Log(
                    Graft.Logger, _appPaths, AppContext.BaseDirectory, Graft.CurrentSettings, project.Root);
            }).ConfigureAwait(true);
        }
        finally
        {
            IsProjectSwitchBusy = false;
        }
    }

    /// <summary>
    /// プロジェクトペイン改善（要望1）: プロジェクトの削除等で一覧が空になり、選択できる
    /// プロジェクトが1件も無くなったときの後始末。<see cref="OnProjectSelected"/>と対になる
    /// 経路で、開いていたタブ・エクスプローラ・検索・クイックオープンを、一度もプロジェクトを
    /// 選んだことが無い起動直後と同じ「プロジェクト未選択」の状態へ戻す（Editor.SetProject・
    /// Explorer.SetProjectAsync・Search/QuickOpen.SetContextはいずれもnullを受け付ける設計のため、
    /// OnProjectSelectedとほぼ同じ形で書ける）。ファイル自体は削除していないため、既に開いていた
    /// タブが指すファイルは実在するが、「どのプロジェクトの一部か」を示す文脈が失われるため
    /// 一貫性のため閉じる。
    /// </summary>
    private async void OnProjectSelectionCleared(object? sender, EventArgs e)
        => await SafeHandler.RunAsync("プロジェクト削除後のクリア", async () =>
        {
            if (_currentProjectId is { } previousId) CaptureProjectState(previousId);

            await Editor.CloseAllAsync().ConfigureAwait(true);
            Editor.SetProject(null);
            await Explorer.SetProjectAsync(null).ConfigureAwait(true);
            Search.SetContext(null, _settings);
            QuickOpen.SetContext(null, _settings);

            _currentProjectId = null;
        }).ConfigureAwait(true);

    /// <summary>
    /// プロジェクトを一覧から削除したとき、その Id の画面の記憶（開いていたタブ・アクティブタブ・展開したフォルダと
    /// ペイン幅。layout.json の projectPaneWidths）を捨てる。
    ///
    /// 【なぜ捨てるか】 Id は Root のパスから決まる（<c>ProjectStore.CreateId</c>）ので、同じ場所を登録し直すと
    /// 同じ Id になる。記憶を残したままだと、削除したはずのプロジェクトのタブ構成が登録し直しで開き直る。
    /// 一覧から消えた Id の項目が layout.json に溜まり続けることにもなる。
    ///
    /// 【現在のプロジェクトの Id も外す】 削除のあとの読み直しで別のプロジェクトへ切り替わるとき、切り替え前の
    /// プロジェクトのタブ構成を書き戻す処理（<see cref="CaptureProjectState"/>）が <see cref="_currentProjectId"/> を
    /// 使う。消した Id のまま残すと、いま捨てた項目を空の状態で作り直してしまう。
    ///
    /// 【それだけでは足りない（CI だけで落ちた競合）】 上の2つは「削除の時点で終わっている処理」にしか効かない。
    /// <see cref="OnProjectSelected"/>（async void）は、Explorer.SetProjectAsync など時間のかかる処理のあとで
    /// <c>_currentProjectId = project.Id</c> を代入する。遅い CI（Actions の Linux ランナー）では、削除の直前に選んだ
    /// プロジェクトの切り替えが削除のあとまで終わらず、代入が消した Id を戻してしまう。すると続く切り替えの
    /// CaptureProjectState が項目を作り直し、「消した Id が layout に残る」というテストの失敗になった
    /// （手元では切り替えが先に終わるので再現しない）。復元（RestoreProjectStateAsync）も同じ項目を作る。
    /// そこで、削除された Id の集合を持ち、書き戻し・復元・代入のどれもが集合を見て何もしないようにして、
    /// 処理の終わる順序に依らず正しくなるようにした。集合から外すのは、同じ Id が改めて選ばれたときだけ
    /// （<see cref="OnProjectSelected"/>の冒頭）。
    /// </summary>
    private void OnProjectRemoved(object? sender, string projectId)
    {
        // 先に印を付けてから消す。印を付ける前に項目を消すと、その隙間に走った書き戻しが作り直せてしまう。
        _removedProjectIds.Add(projectId);
        Graft.Layout.ProjectPaneWidths.Remove(projectId);
        if (string.Equals(_currentProjectId, projectId, StringComparison.Ordinal)) _currentProjectId = null;
    }

    /// <summary>
    /// 3.2: 切替前プロジェクトの開いていたタブ（相対パス・アクティブタブ・カーソル位置）と
    /// エクスプローラの展開状態を、そのプロジェクトのProjectPaneLayoutへ書き戻す。
    /// 実際のlayout.jsonへの永続化はShellWindow側の既存の終了時保存処理が担う。
    /// </summary>
    private void CaptureProjectState(string projectId)
    {
        // 削除された Id は記憶しない（GetOrCreatePaneLayout が消した項目を作り直してしまうため）。
        if (_removedProjectIds.Contains(projectId)) return;

        var layout = WindowLayoutStore.GetOrCreatePaneLayout(Graft.Layout, projectId);
        // 差分タブ（9.2/4.8）はSessionを持たないため記憶対象から除く。
        layout.OpenTabs = Editor.Tabs
            .Where(t => t.Kind == EditorTabKind.Document)
            .Select(t => new OpenTabState { RelativePath = t.Session.RelativePath, CaretLine = t.CaretLine, CaretColumn = t.CaretColumn })
            .ToList();
        layout.ActiveTabPath = Editor.ActiveTab is { Kind: EditorTabKind.Document } active ? active.Session.RelativePath : null;
        layout.ExpandedFolders = Explorer.GetExpandedFolderPaths().ToList();
    }

    /// <summary>
    /// 3.2: 新しく選択されたプロジェクトのProjectPaneLayoutから、タブ構成・アクティブタブ・
    /// エクスプローラの展開状態を復元する。復元時に存在しなくなったファイルは黙って読み飛ばす。
    /// </summary>
    private async Task RestoreProjectStateAsync(Project project)
    {
        var layout = WindowLayoutStore.GetOrCreatePaneLayout(Graft.Layout, project.Id);
        foreach (var tab in layout.OpenTabs)
        {
            var fullPath = Path.Combine(project.Root, tab.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath)) continue;
            var opened = await Editor.OpenFileAsync(fullPath, preview: false, line: tab.CaretLine).ConfigureAwait(true);
            if (opened.IsSuccess) opened.Value.CaretColumn = tab.CaretColumn;
        }

        if (layout.ActiveTabPath is { } activePath)
        {
            var activeTab = Editor.Tabs.FirstOrDefault(t => t.Kind == EditorTabKind.Document && t.Session.RelativePath == activePath);
            if (activeTab is not null) Editor.ActiveTab = activeTab;
        }

        foreach (var folder in layout.ExpandedFolders) await Explorer.ExpandPathAsync(folder).ConfigureAwait(true);
    }
}
