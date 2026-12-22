using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Graft.Core;
using Graft.Core.Vba;
using Graft.Features;
using Graft.Infra;
using Graft.Platform;

namespace Graft.ViewModels;

/// <summary>
/// 仕様書10章のコンテキスト収集UIを担う。収集モードの選択、ファイルの3状態選択（内容も出す／
/// 構成だけ／出さない）、除外規則の確認、出力前の概算トークン数表示（10.4）と目安超過時の
/// 助言表示、クリップボードへのコピー・ファイルへの保存を行う。
/// </summary>
public sealed partial class ContextCollectViewModel : ObservableObject, IDisposable
{
    // 10.3出力形式のファイル見出し「# 相対パス  (ハッシュ)」を検出する正規表現（前提・ツリー見出しは末尾の(ハッシュ)が無く誤検出しない）。
    private static readonly Regex FileHeaderPattern = new(@"^# (?<path>.+?)  \((?<hash>[0-9a-fA-F]+)\)$", RegexOptions.Compiled);

    /// <summary>3状態の記録・復元に使う保存済み状態の反映を、チェック連打1回にまとめる間隔。</summary>
    private const int PersistDebounceMs = 300;

    /// <summary>
    /// プレビュー欄に載せる最大行数。これを超えた分は末尾の注記1行へ畳む。
    ///
    /// プレビューは「AIへ渡す内容を目視で確かめる」ためのもので、全文を延々とスクロールして
    /// 読む使い方は想定していない。一方で上限を設けないと、点検で問題になった2400ファイル・
    /// 66MB級のプロジェクトでは150万行前後の<see cref="PreviewLine"/>を組み立てることになり、
    /// スレッドプールへ逃がしても数秒とメモリを食う。5万行あれば確認用途には十分で、かつ
    /// 組み立ては実測で数十ミリ秒に収まる。
    ///
    /// 上限が効くのはプレビュー表示だけで、クリップボードへのコピー・ファイルへの保存の
    /// 内容はここで一切削らない（<see cref="CollectAsync"/>が返す<c>ContextResult.Text</c>は
    /// 常に全文）。畳んだ場合はその旨を末尾の1行で明示する。
    /// </summary>
    private const int MaxPreviewLines = 50_000;

    private readonly ContextCollector _collector;
    private readonly RevisionStore _revisionStore;
    private readonly ProjectStore _projectStore;
    private readonly IUiServices _ui;
    private readonly IDialogService _dialogs;
    private readonly IUiTimer _persistTimer;
    private readonly IUiTimer _filterTimer;
    private readonly GitIntegration _git;
    private Project _project; private readonly Settings _settings;
    private readonly VbaContextPullAsync? _vbaPull;

    private ContextMode _selectedMode = ContextMode.TreeAndSelected;
    private RevisionOption? _selectedRevision;
    private ContextFileNodeViewModel? _selectedFile;
    private int _estimatedTokens;
    private bool _exceedsWarnThreshold;
    private bool _isScanning;
    private bool _isEmpty;
    private GraftIssue? _errorIssue;
    private string? _statusMessage;
    private Func<string?>? _sizeStatus;
    private string _newExcludePattern = string.Empty;
    private IReadOnlyList<PreviewLine> _previewLines = Array.Empty<PreviewLine>();

    /// <summary>直近のScanAsync結果。トークン数の概算（SizeBytes基準）に使う。</summary>
    private IReadOnlyList<ContextFileNode> _lastScan = Array.Empty<ContextFileNode>();

    /// <summary>相対パス（ディレクトリは"" =ルート）→直下の子ノード一覧。フォルダの一括切替・集計計算に使う。</summary>
    private Dictionary<string, List<ContextFileNodeViewModel>> _childrenByPath = new(StringComparer.Ordinal);

    /// <param name="git">
    /// 「gitの変更ファイルだけ」で使う git 連携。省略時は既定の実装。引数にしているのは、
    /// テストが git の有無・出力を差し替えられるようにするため（ほかの呼び出し元は渡さなくてよい）。
    /// </param>
    /// <param name="vbaPull">
    /// 走査の前に Excel から最新を取り込む処理（Excel VBA 連携。仕様書_VBA連携 7.2）。VBA プロジェクトのときだけ
    /// <c>MainViewModel</c> が渡す。null（通常のファイルプロジェクト、テスト）なら何もしない。
    /// </param>
    /// <param name="vbaWorkbookInfo">
    /// ブックの情報（仕様書_ブックの情報と依頼の観点 5章）を Excel から取る窓口。VBA プロジェクトのときだけ
    /// <c>MainViewModel</c> が渡す。null なら「ブックの情報」の行は出ず、Excel も呼ばない。
    /// </param>
    public ContextCollectViewModel(
        AppPaths appPaths, ProjectStore projectStore, Project project, Settings settings, IUiServices ui, IDialogService dialogs,
        GitIntegration? git = null, VbaContextPullAsync? vbaPull = null, VbaWorkbookInfoSource? vbaWorkbookInfo = null)
    {
        ArgumentNullException.ThrowIfNull(appPaths);
        _projectStore = projectStore ?? throw new ArgumentNullException(nameof(projectStore));
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _collector = new ContextCollector(appPaths);
        _revisionStore = new RevisionStore(appPaths);
        _persistTimer = ui.CreateTimer(TimeSpan.FromMilliseconds(PersistDebounceMs), OnPersistTick);
        _filterTimer = ui.CreateTimer(TimeSpan.FromMilliseconds(FilterDebounceMs), OnFilterTick);
        _focusPersistTimer = ui.CreateTimer(TimeSpan.FromMilliseconds(FocusPersistDebounceMs), OnFocusPersistTick);
        _focusStore = new PromptFocusStore(appPaths);
        // 依頼の観点: 組み込みの17件で最初から並べ、前回の選択を復元する。自作の観点は
        // ReloadFocusAsync で読み込んだあとに加わる（ContextCollectViewModel.Focus.cs）。
        Focus = new PromptFocusSelectionViewModel(PromptFocusStore.BuiltIns, project.Vba is not null, project.Overrides.PromptFocusIds);
        Focus.Changed += OnFocusChanged;
        _git = git ?? new GitIntegration();
        _vbaPull = vbaPull;
        _workbookInfoSource = vbaWorkbookInfo;
        InitializeWorkbookInfo(project, vbaWorkbookInfo);
        InitializeRibbon(project, vbaWorkbookInfo);

        Modes = new ObservableCollection<ModeOption>
        {
            new("ツリーのみ", ContextMode.TreeOnly), new("選択ファイル", ContextMode.SelectedFiles),
            new("ツリー＋選択", ContextMode.TreeAndSelected), new("差分のみ", ContextMode.ChangedSince),
        };
        Revisions = new ObservableCollection<RevisionOption>();
        Files = new ObservableCollection<ContextFileNodeViewModel>();
        _displayedFiles = Files;
        ExtraExcludes = new ObservableCollection<string>(project.Overrides.Excludes);

        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), context: "コンテキスト対象の再走査");
        PreviewCommand = new AsyncRelayCommand(PreviewAsync, () => !_isScanning, context: "コンテキストのプレビュー");
        CopyCommand = new AsyncRelayCommand(CopyAsync, () => !_isScanning, context: "コンテキストのコピー");
        SaveToFileCommand = new AsyncRelayCommand(SaveToFileAsync, () => !_isScanning, context: "コンテキストのファイル保存");
        CycleStateCommand = new RelayCommand<ContextFileNodeViewModel>(node => { if (node is not null) CycleState(node); });
        CycleSelectedStateCommand = new RelayCommand(
            () => { if (_selectedFile is not null) CycleState(_selectedFile); },
            () => _selectedFile is { IsExcluded: false } && ShowFileTree);
        AddExcludeCommand = new AsyncRelayCommand(
            AddExcludeAsync, () => !string.IsNullOrWhiteSpace(_newExcludePattern), context: "除外パターンの追加");
        RemoveExcludeCommand = new RelayCommand<string>(pattern => _ = RemoveExcludeAsync(pattern));
        ClearFilterCommand = new RelayCommand(() => FilterText = string.Empty, () => _filterText.Length > 0);
        SelectGitChangedCommand = new AsyncRelayCommand(
            SelectGitChangedAsync, () => _gitAvailability == GitAvailability.Available && !_isScanning,
            context: "gitの変更ファイルの選択");
    }

    public Project Project => _project;

    public ObservableCollection<ModeOption> Modes { get; }
    public ObservableCollection<RevisionOption> Revisions { get; }

    /// <summary>
    /// ファイル一覧。先頭（インデックス0）には常に「すべて」行（プロジェクトルート、
    /// <see cref="ContextFileNodeViewModel.IsRoot"/>=true）が入る（<see cref="IsEmpty"/>のときを
    /// 除く。<see cref="RefreshAsync"/>参照）。
    ///
    /// 【なぜルートを実ノードと同じ1件としてFilesへ混ぜたか】
    /// 当初はFilesの外（ListBoxの上）に専用の行を追加する設計で作ったが、それだと行の見た目
    /// （ContextCollectWindow.axamlのButton Classes="stateToggle" + IconGlyphの
    /// Classes.stateXxxの束ね方）の定義が2箇所に分かれる。このリポジトリでは過去に、同じ
    /// 見た目の部品が2つ存在したことが原因の不具合を踏んでいるため、ListBox.ItemTemplateという
    /// 唯一の定義を使い回せる「Filesの先頭に混ぜる」ほうを選んだ。ルートはIsDirectory=trueの
    /// 通常のディレクトリ行として扱われるため、<see cref="CycleState"/>・
    /// <see cref="ApplyStateRecursive"/>（配下への再帰適用）は一切手を加えなくてもそのまま働く
    /// （ルートの子は<c>_childrenByPath[""]</c>で引ける。この空文字キーはルートを混ぜる前から
    /// 存在した「ルート直下の子」を指すキーで、混ぜたことで意味は変わらない）。
    ///
    /// 一方、Filesを走査する既存の集計ロジック（<see cref="UpdateApproxTokenEstimate"/>・
    /// <see cref="EstimateTreeSectionChars"/>・<see cref="CollectAsync"/>のselectedPaths/
    /// hiddenPaths算出）には影響が及ぶため、それぞれ個別に手当てしている
    /// （<see cref="EstimateTreeSectionChars"/>のコメント参照。selectedPaths/hiddenPathsの
    /// 算出自体は<c>IsDirectory: false</c>で絞り込む実装のため、ルート（常にIsDirectory=true）
    /// は元から対象外で変更不要）。
    /// </summary>
    public ObservableCollection<ContextFileNodeViewModel> Files { get; }

    /// <summary>
    /// 「すべて」行（<see cref="Files"/>の先頭に入っているプロジェクトルート行）への参照。
    /// テスト・将来のUIから毎回<c>Files[0]</c>と書かずに済むようにするための便宜プロパティ。
    /// <see cref="IsEmpty"/>のときはルート行自体をFilesへ入れていないため例外を投げる
    /// （呼び出し側にIsEmptyの確認漏れがあることを早期に気付かせるため、nullを返して
    /// 呼び出し側にnull条件演算子を強いるよりも、境界条件をここで明確にする狙い）。
    /// </summary>
    public ContextFileNodeViewModel RootNode => Files.Count > 0 && Files[0].IsRoot
        ? Files[0]
        : throw new InvalidOperationException("ファイル一覧が空のときはRootNodeを参照できません（先にIsEmptyを確認してください）。");

    /// <summary>
    /// 8.6: 出力プレビューの行（シンタックストークン付き）。プレビュー・コピー実行時に、
    /// 組み立て済みのリストごと差し替える。
    ///
    /// 【ObservableCollectionへ1行ずつAddする方式をやめた理由（実測値つき）】
    /// 以前は<c>ObservableCollection</c>と「CollectionChangedのたびにPreviewLines自体の
    /// PropertyChangedを発火させる」仕掛けの組み合わせだった。ContextCollectWindow.axamlの
    /// プレビュー欄・空状態プレースホルダが IsVisible="{Binding PreviewLines,
    /// Converter=...HasItems/IsEmptyCollection}" というコレクション「への参照」を対象にした
    /// 値バインディングで、Clear()/Add()だけでは再評価されず「プレビューを押しても何も出ない」
    /// 不具合になったための対処だった（SettingsViewModel.ValidationIssuesと同じ事情）。
    ///
    /// ところがこの形は「Add 1回ごとにコレクション全体のバインドを再評価させる」ことになり、
    /// 行数の2乗で効いてくる。点検で、2400ファイル・66MBのプロジェクトで「プレビュー」を
    /// 押すと2.5〜4.5秒間、画面が1ピクセルも変化しない（マウスを動かしてもホバー強調が
    /// 一切追従しない）ことが実測されている。
    ///
    /// 参照ごと差し替える方式なら、バインドの再評価は差し替えの1回だけで済み、ListBox側の
    /// 仮想化もそのまま効く。差し替え時にもPropertyChangedは飛ぶため、当初の不具合
    /// （再評価されず何も出ない）は引き続き塞がれている。
    /// 型を<c>IReadOnlyList</c>にしているのは、実体（<c>List</c>）が<c>ICollection</c>を
    /// 実装していれば上記のコンバータ（HasItems/IsEmptyCollection）がそのまま働くため。
    /// </summary>
    public IReadOnlyList<PreviewLine> PreviewLines
    {
        get => _previewLines;
        private set => SetProperty(ref _previewLines, value);
    }

    /// <summary>10.2: 既定除外・.gitignore に加え、プロジェクト単位で追加した除外パターン。</summary>
    public ObservableCollection<string> ExtraExcludes { get; }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand PreviewCommand { get; }
    public AsyncRelayCommand CopyCommand { get; }
    /// <summary>「ファイルへ保存」。名前を付けて保存ダイアログを表示し、Markdown形式で書き出す。</summary>
    public AsyncRelayCommand SaveToFileCommand { get; }
    /// <summary>行のアイコンをクリックしたときの3状態切替（ファイルは自身、フォルダは配下一括）。</summary>
    public RelayCommand<ContextFileNodeViewModel> CycleStateCommand { get; }
    /// <summary>Spaceキーで選択中の行の3状態を切り替える（旧ToggleSelectedCommand相当）。</summary>
    public RelayCommand CycleSelectedStateCommand { get; }
    public AsyncRelayCommand AddExcludeCommand { get; }
    public RelayCommand<string> RemoveExcludeCommand { get; }

    public ContextMode SelectedMode
    {
        get => _selectedMode;
        set => SetProperty(ref _selectedMode, value, OnModeChanged);
    }

    public RevisionOption? SelectedRevision
    {
        get => _selectedRevision;
        set => SetProperty(ref _selectedRevision, value);
    }

    public ContextFileNodeViewModel? SelectedFile
    {
        get => _selectedFile;
        set => SetProperty(ref _selectedFile, value, () => CycleSelectedStateCommand.RaiseCanExecuteChanged());
    }

    public bool ShowFileTree => _selectedMode is ContextMode.SelectedFiles or ContextMode.TreeAndSelected;

    public bool ShowRevisionPicker => _selectedMode == ContextMode.ChangedSince;

    public string NewExcludePattern
    {
        get => _newExcludePattern;
        set => SetProperty(ref _newExcludePattern, value, () => AddExcludeCommand.RaiseCanExecuteChanged());
    }

    /// <summary>10.4: 出力前の概算トークン数。</summary>
    public int EstimatedTokens
    {
        get => _estimatedTokens;
        private set => SetProperty(ref _estimatedTokens, value);
    }

    /// <summary>
    /// 10.4: 推定トークン数が<see cref="TokenWarnThreshold"/>を超えたかどうかのフラグ。
    /// あくまで「AIへ一度に渡すには大きいかもしれない」という目安であり、Graft側の上限では
    /// ない。超過してもコピー・保存そのものは妨げず、その旨を助言としてステータスへ添える
    /// ためだけに使う（<see cref="CopyAsync"/>のコメント参照）。
    /// </summary>
    public bool ExceedsWarnThreshold
    {
        get => _exceedsWarnThreshold;
        private set => SetProperty(ref _exceedsWarnThreshold, value);
    }

    public int TokenWarnThreshold => _settings.Context.TokenWarnThreshold;

    /// <summary>8.8: 読み込み中インジケータ。</summary>
    public bool IsScanning
    {
        get => _isScanning;
        // PreviewCommand/CopyCommand/SaveToFileCommandのCanExecuteは!_isScanningを見ている。
        // AsyncRelayCommand.Executeは「自分が実行中かどうか」でしか再評価を促さないため、
        // 押したボタン以外（例: プレビュー中のコピーボタン）は、ここで明示的に再評価を
        // 促さないと押せる見た目のまま残ってしまう。
        private set => SetProperty(ref _isScanning, value, () => PreviewCommand.RaiseCanExecuteChanged());
    }

    /// <summary>8.8: 空状態。走査対象ファイルが1件もない場合。</summary>
    public bool IsEmpty
    {
        get => _isEmpty;
        private set => SetProperty(ref _isEmpty, value);
    }

    /// <summary>8.8: エラー状態（コード＋対処方法）。</summary>
    public GraftIssue? ErrorIssue
    {
        get => _errorIssue;
        private set => SetProperty(ref _errorIssue, value);
    }

    /// <summary>
    /// 画面下の状況の文。トークン数に触れる文（大きさの助言・コピー／保存／プレビューの結果）は
    /// <see cref="SetSizeStatus"/> で入れる。ここへ直接代入した文は、別の文で上書きするまで変わらない。
    /// </summary>
    public string? StatusMessage
    {
        get => _statusMessage;
        // 直接代入は「別の文に替わった」ことなので、数字に追従させる仕組みは外す
        // （外さないと、gitの結果などの文を、あとから古い助言の文が上書きしてしまう）。
        private set
        {
            _sizeStatus = null;
            SetProperty(ref _statusMessage, value);
        }
    }

    /// <summary>
    /// トークン数を含む状況の文を、<paramref name="build"/> の結果として出し、以後はトークン数が変わるたびに作り直す。
    ///
    /// 【なぜ文字列を一度作って終わりにしないか（実機で報告された食い違いの原因）】
    /// 以前は、走査の直後に「推定 約90427トークン」という文字列を作って <see cref="StatusMessage"/> へ入れ、
    /// それきりだった。一方、ボタンの横の「推定トークン数」は <see cref="EstimatedTokens"/> のバインドなので、
    /// そのあとの選択の変更・保存済みの選択の復元・ブックの情報やリボンの取得・依頼の観点の選択のたびに
    /// 「約85365トークン」へ追従する。結果、上の文と下の行の数字が食い違った（利用者の画面で確認）。
    /// 数字を含む文は、数字の元（<see cref="UpdateApproxTokenEstimate"/>）が変わるたびに、同じ書き方で
    /// 作り直すようにして、構造的に食い違わせない。
    ///
    /// <paramref name="build"/> が null を返したとき（目安以下になり、助言が要らなくなったとき）は、文を消す。
    /// </summary>
    private void SetSizeStatus(Func<string?> build)
    {
        StatusMessage = build();
        _sizeStatus = build;
    }

    /// <summary>数字に追従する文があれば、いまのトークン数で作り直す。</summary>
    private void RefreshSizeStatus()
    {
        if (_sizeStatus is not { } build) return;
        SetProperty(ref _statusMessage, build(), nameof(StatusMessage));
    }

    /// <summary>
    /// 初期表示時に一度呼び出し、ファイルツリーを走査する。あわせて「gitの変更ファイルだけ」が
    /// 使えるか（git が見つかり、プロジェクトがリポジトリの中か）を調べる。
    ///
    /// git の確認は走査と**並行**で始める（どちらも別スレッドの仕事で、互いに待つ理由が無いため、
    /// 窓を開くまでの時間を git の起動ぶん延ばさない）。確認が終わるまでボタンは無効のまま
    /// （<see cref="GitAvailability.Checking"/>）。
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var gitCheck = _git.CheckCommitPreflightAsync(_project.Root, ct);
        try
        {
            await ReloadFocusAsync(ct).ConfigureAwait(true);
            await RefreshAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            // 走査が失敗・中断しても、起動済みの git の確認は必ず待って結果を反映する
            // （待たずに放置すると、例外が観測されないタスクとして残る）。
            try
            {
                ApplyGitAvailability(await gitCheck.ConfigureAwait(true));
            }
            catch (OperationCanceledException)
            {
                // 窓を閉じるなどで中断された。確認の結果は不要なので、元の中断をそのまま伝える。
            }
        }
    }

    /// <summary>
    /// 衝突ダイアログ（<c>VbaConflictWindow</c>）を出して利用者の選択を返す。コンテキスト収集の窓がモーダルで開いている間は、
    /// その窓が自分を親にして出す（メインウィンドウを親にすると、モーダルの裏に回って操作できない）。窓を開かない経路
    /// （依頼文コピー・グローバルホットキー）では未設定のままで、<c>MainViewModel</c> の既定（メインウィンドウ）で出る。
    /// 窓が閉じるときは null に戻すこと。
    /// </summary>
    public Func<VbaConflictRequest, Task<VbaConflictDecision?>>? ShowVbaConflictAsync { get; set; }

    /// <summary>衝突ダイアログの ViewModel を作る（<see cref="ShowVbaConflictAsync"/> を窓が配線するときに使う）。</summary>
    public VbaConflictViewModel CreateVbaConflictViewModel(VbaConflictRequest request) => new(request, _settings, _ui);

    /// <summary>
    /// 直近の Excel からの取り込みで出た警告（「Excel の最新を取り込めていません」など）。無ければ null。
    /// 窓を開かない経路（依頼文コピー）が、自分の画面に出すために読む。
    /// </summary>
    public string? VbaPullWarning { get; private set; }

    /// <summary>
    /// Excel から最新を取り込む（VBA プロジェクトで、設定 <c>Vba.PullOnContextOpen</c> が有効なときだけ）。
    /// 失敗や衝突の「中止」でも収集は止めず、ミラーの現在の内容で続ける。代わりに警告を 1 件、
    /// <see cref="StatusMessage"/> と <see cref="VbaPullWarning"/> に残す。
    /// </summary>
    public async Task PullFromExcelAsync(CancellationToken ct = default)
    {
        VbaPullWarning = null;
        if (_vbaPull is null) return;

        var warning = await _vbaPull(ShowVbaConflictAsync, ct).ConfigureAwait(true);
        VbaPullWarning = warning;
        if (warning is not null) StatusMessage = VbaWarning;
    }

    /// <summary>デバウンス用タイマーを止める。プロジェクト切替でこのインスタンスを捨てる際に呼ぶ。</summary>
    public void Dispose()
    {
        _persistTimer.Dispose();
        _filterTimer.Dispose();
        // 観点の選択は、保存待ちのまま破棄すると利用者の最後の操作が失われる（プロジェクトを切り替えた直後など）。
        // ファイルの3状態と違い、保存は Id 指定の ProjectStore.UpdateAsync なので、古いインスタンスからでも
        // 他の項目を巻き戻さず安全に書ける。タイマーは止めたうえで、残っていた分だけここで1回書く。
        _focusPersistTimer.Dispose();
        Focus.Changed -= OnFocusChanged;
        // ブックの情報（値の見本を含みうる）は、このインスタンスの寿命より長く持たない。ディスクには元々書いていない。
        _workbookSnapshot = null;
        ReleaseRibbon();
        // 画面に残るプレビュー（見本を含みうる）も手放す。
        _previewLines = Array.Empty<PreviewLine>();
        if (_focusPersistPending)
        {
            _focusPersistPending = false;
            _ = PersistFocusAsync();
        }
    }

    private void OnModeChanged()
    {
        OnPropertyChanged(nameof(ShowFileTree));
        OnPropertyChanged(nameof(ShowRevisionPicker));
        CycleSelectedStateCommand.RaiseCanExecuteChanged();
        if (_selectedMode == ContextMode.ChangedSince && Revisions.Count == 0)
        {
            _ = LoadRevisionsAsync();
        }
    }

    private async Task LoadRevisionsAsync()
    {
        var result = await _revisionStore.ListAsync(_project.Id).ConfigureAwait(true);
        Revisions.Clear();
        if (!result.IsSuccess) return;
        foreach (var summary in result.Value)
        {
            Revisions.Add(new RevisionOption(summary.Manifest.Revision, summary.Manifest.Summary ?? "(要約なし)"));
        }
        SelectedRevision = Revisions.FirstOrDefault();
    }

    private async Task RefreshAsync(CancellationToken ct = default)
    {
        IsScanning = true;
        ErrorIssue = null;
        try
        {
            // Excel VBA 連携（仕様書_VBA連携 7.2）: 走査の前に Excel の最新を取り込む。走査より後に取り込むと、
            // 古い本文を前提に作ったツリー・トークン数の概算が、取り込み後の内容と食い違う。
            await PullFromExcelAsync(ct).ConfigureAwait(true);
            // ブックの情報（仕様書_ブックの情報と依頼の観点 5.4）も、Pull の直後に取る。Pull と同じ契機。
            // 失敗しても収集は止めない（警告にして続ける）。
            await FetchWorkbookInfoAsync(ct).ConfigureAwait(true);

            // ScanAsyncの中身（GitignoreFilterの構築とディレクトリの全走査）は、.gitignoreが
            // 無いプロジェクトでは一度もawaitで中断せず最後まで同期に走りきる。呼び出し元が
            // UIスレッドのため、そのまま呼ぶとフォルダの大きさに比例して画面が止まる。
            // ExplorerFilterService.FindMatchesAsyncと同じく、明示的にスレッドプールへ逃がす。
            var scan = await Task.Run(() => _collector.ScanAsync(_project, _settings, ct), ct).ConfigureAwait(true);
            if (!scan.IsSuccess)
            {
                ErrorIssue = scan.Errors.FirstOrDefault();
                Files.Clear();
                _lastScan = Array.Empty<ContextFileNode>();
                IsEmpty = false;
                ApplyFilter();
                return;
            }

            _lastScan = scan.Value;
            Files.Clear();
            // 利用者の要望: プロジェクトルート直下のファイルには「配下をまとめて切り替える親」が
            // 無かった（Filesに入るのはルート直下から始まる実ノードのみだったため）。先頭に
            // 「すべて」行を1件差し込み、既存のフォルダ行とまったく同じ操作（Files.RootNodeの
            // コメント参照）でプロジェクト全体を一括切替できるようにする。対象ファイルが1件も
            // 無いとき（IsEmpty）はルート行を切り替えても何も起きないため入れない
            // （要件: 空のプロジェクトでルート行が表示されない。IsEmpty=trueだとListBox自体が
            // ContextCollectWindow.axamlのIsVisible="{Binding !IsEmpty}"で非表示になるため実害は
            // 無いが、Filesの中身を「実際に走査された対象がある場合のみ」に保っておくほうが
            // IsEmptyの意味（対象ファイルが1件も無い）とも一貫する）。
            if (scan.Value.Count > 0)
            {
                Files.Add(ContextFileNodeViewModel.CreateRoot());
            }
            foreach (var node in scan.Value)
            {
                // 課題3: 既定は全部「内容も出す」（ContextFileNodeViewModelのコンストラクタで設定）。
                Files.Add(new ContextFileNodeViewModel(node));
            }
            IsEmpty = scan.Value.Count == 0;

            RebuildChildrenMap();
            await ApplyPersistedStatesAsync().ConfigureAwait(true);
            RecomputeDirectoryStates();
            UpdateApproxTokenEstimate();
            WarnIfDefaultSelectionIsLarge();

            // Filesを作り直したので、入力中の絞り込みがあれば新しいノードに対して掛け直す
            // （除外パターンの追加・削除で再走査したあとも、絞り込みが生きたまま一覧が最新になる）。
            ApplyFilter();
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>プレビュータブを開いたときの組み立て（窓から呼ぶ）。中身は <see cref="PreviewCommand"/> と同じ。</summary>
    internal Task ShowPreviewAsync() => PreviewAsync();

    private async Task PreviewAsync()
    {
        var result = await CollectAsync().ConfigureAwait(true);
        if (result is null) return;

        // 推定トークン数は、下のボタンの行にいつも出ている。ここで同じ数字をもう一度出さない。大きすぎるかもしれない
        // ときの助言だけを出す（小さいときは、直前の操作の結果の文を消さない）。
        if (ExceedsWarnThreshold) SetSizeStatus(BuildSizeAdvice);
    }

    /// <summary>
    /// 課題（本命・実機で報告された不具合そのもの）: 推定トークン数が10.4の閾値
    /// （<see cref="TokenWarnThreshold"/>）を超えても、必ずクリップボードへ全文を書く。
    ///
    /// 【なぜ「超過時は書かずreturn」をやめたか】
    /// 以前はここで超過時に早期returnし、<see cref="IClipboardAccess.SetText"/>を一切呼ばずに
    /// 終わっていた。ところがStatusMessageの表示自体はこの分岐でも更新されるため、利用者には
    /// 「コピーした」ように見える。実際にはクリップボードの中身は前回コピーした時点のまま
    /// 変わっておらず、そのままAIとの会話に貼り付けると古い内容が出る。これが「コンテキスト
    /// 収集で内容が欠落している」という利用者報告の正体で、内容が途中で切り詰められたのでは
    /// なく、そもそも書き込まれていなかった。
    ///
    /// 推定トークン数の閾値は「AIが一度に読み切れないかもしれない」という目安であって、
    /// Graft自身が何かを禁止しているわけではない（<see cref="ExceedsWarnThreshold"/>のコメント
    /// 参照）。目安を理由に本来の操作（コピー）を取り消すのは筋が違う。<see cref="SaveToFileAsync"/>
    /// も同じ方針（超過していても書き出す）にすでになっているため、今回の修正でコピーもそれに
    /// 揃えたことになる。将来また「大きいときは止めよう」と戻さないための歯止めとして、この
    /// 経緯をここに残す。
    /// </summary>
    private async Task CopyAsync()
    {
        var result = await CollectAsync().ConfigureAwait(true);
        if (result is null) return;

        _ui.Clipboard.SetText(result.Text);
        SetSizeStatus(() => ExceedsWarnThreshold
            ? $"クリップボードにコピーしました。{BuildSizeAdvice()}"
            : "クリップボードにコピーしました。");
    }

    /// <summary>
    /// 課題1: 名前を付けて保存ダイアログを表示し、Markdown形式のテキストとして書き出す。
    /// <see cref="CopyAsync"/>と同じ方針で、推定トークン数が閾値を超えていても保存は必ず行う
    /// （閾値は制限ではなく目安にすぎないため。<see cref="ExceedsWarnThreshold"/>のコメント
    /// 参照）。超えている場合は、保存できたことを先に伝えたうえで大きさの助言を続けて添える
    /// （「超えていますが保存しました」のような、本来なら保存されないところを特別扱いした
    /// かのような言い方はしない。常に保存されるのが正しい動作のため）。
    /// </summary>
    private async Task SaveToFileAsync()
    {
        var result = await CollectAsync().ConfigureAwait(true);
        if (result is null) return;

        var suggested = BuildDefaultFileName(_project.DisplayName, DateTimeOffset.Now);
        var path = await _dialogs.SaveFileAsync("コンテキストをファイルへ保存", suggested, new[] { ".md" }).ConfigureAwait(true);
        if (path is null) return; // キャンセル

        var bytes = Encoding.UTF8.GetBytes(result.Text);
        var write = await SafeFileWriter.ReplaceAsync(path, bytes).ConfigureAwait(true);
        if (!write.IsSuccess)
        {
            var issue = write.Errors.FirstOrDefault();
            var reason = issue is not null
                ? $"{issue.ToDisplayText()}（対処: {issue.Remedy}）"
                : "原因不明のエラーが発生しました。";
            StatusMessage = "ファイルへの保存に失敗しました。";
            await _dialogs.ShowMessageAsync("保存に失敗しました", reason).ConfigureAwait(true);
            return;
        }

        SetSizeStatus(() => ExceedsWarnThreshold
            ? $"保存しました。{BuildSizeAdvice()}保存先: {path}"
            : $"保存しました。保存先: {path}");
    }

    /// <summary>
    /// 推定トークン数についての助言文言（コピー・保存・プレビュー・既定選択時の注意喚起で共通
    /// 利用）。「上限」「超過」という、Graftが拒否しているかのように読める語をあえて避け、
    /// 「目安」「かもしれない」という助言の言い回しに統一する（このIssueの要望そのもの）。
    /// </summary>
    private string BuildSizeAdvice()
        => $"推定 約{EstimatedTokens}トークンとなり、AIへ一度に渡すには大きいかもしれません（目安: 約{TokenWarnThreshold}トークン）。"
            + "lib/ など不要なフォルダを「構成だけ」または「出さない」に切り替えると軽くできます。";

    /// <summary>既定のファイル名を「プロジェクト名_yyyyMMdd_HHmm.md」の形式で組み立てる。</summary>
    private static string BuildDefaultFileName(string projectDisplayName, DateTimeOffset timestamp)
        => $"{SanitizeForFileName(projectDisplayName)}_{timestamp:yyyyMMdd_HHmm}.md";

    /// <summary>ファイル名として使えない文字を "_" に置き換える。全滅した場合は既定名で代替する。</summary>
    private static string SanitizeForFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var sanitized = new string(chars).Trim();
        return sanitized.Length == 0 ? "graft-context" : sanitized;
    }

    private async Task<ContextResult?> CollectAsync()
    {
        // 入力欄に打っている途中の範囲・行数を、出力の前に確定する（LostFocus に頼らない。ブックの情報の入力欄の説明参照）。
        await CommitPendingInputsAsync().ConfigureAwait(true);

        // Files先頭の「すべて」行（RootNode）はIsDirectory=trueのため、下の2つの
        // Where(f => f is { IsDirectory: false, ... })で自動的に対象外になる。ルートを
        // Filesへ混ぜるにあたってここは変更不要（Files.RootNodeのコメント参照）。
        var selectedPaths = Files.Where(f => f is { IsDirectory: false, IsExcluded: false, State: ContextFileState.Full })
            .Select(f => f.RelativePath).ToArray();
        var hiddenPaths = Files.Where(f => f is { IsDirectory: false, IsExcluded: false, State: ContextFileState.Hidden })
            .Select(f => f.RelativePath).ToArray();

        var request = new ContextRequest
        {
            Project = _project,
            Settings = _settings,
            Mode = _selectedMode,
            SelectedPaths = selectedPaths,
            HiddenPaths = hiddenPaths,
            SinceRevision = _selectedRevision?.Revision,
            FocusText = BuildFocusText(),
            WorkbookInfoText = BuildWorkbookInfoText(),
            RibbonText = BuildRibbonText(),
            RibbonTextFor = BuildRibbonTextFor(),
        };

        // 8.8: 収集本体（プレビュー・コピー・ファイル保存）にも待機表示を出す。従来は
        // RefreshAsync（再走査）だけがIsScanningを立てており、点検で「プレビューを押すと
        // 2.5〜4.5秒間まったく反応が無いのに、プログレスバーすら出ない」状態になっていた。
        IsScanning = true;
        try
        {
            // ContextCollector.CollectAsyncは、内部の待機が実I/Oで中断しない限り呼び出し元の
            // スレッドで走りきる（ScanAsyncのディレクトリ全走査・テキストの組み立てはすべて
            // 同期処理）。UIスレッドを塞がないよう、まるごとスレッドプールへ逃がす。
            var result = await Task.Run(() => _collector.CollectAsync(request)).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                ErrorIssue = result.Errors.FirstOrDefault();
                return null;
            }

            ErrorIssue = null;
            EstimatedTokens = result.Value.EstimatedTokens;
            ExceedsWarnThreshold = result.Value.ExceedsWarnThreshold;

            // 字句解析（SyntaxLexer）は出力全行に対して走るため、これもUIスレッドで回しては
            // ならない。設定・モードはUIスレッド側でスナップショットしてから渡し、別スレッドから
            // ViewModelの状態を読まないようにする。
            var syntaxEnabled = _settings.Syntax.Enabled && _selectedMode != ContextMode.ChangedSince;
            var text = result.Value.Text;
            PreviewLines = await Task.Run(() => BuildPreviewLines(text, syntaxEnabled)).ConfigureAwait(true);
            return result.Value;
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>
    /// 8.6: 実際の出力テキストをファイル見出しで区切り、区間ごとに拡張子別の<see cref="SyntaxLexer"/>で
    /// 走査する。syntax.enabled=false・言語ルール無し・差分のみモード（対象解決が煩雑なため）は
    /// プレーン表示へフォールバックする（コピー結果自体には一切影響しない）。
    ///
    /// ViewModelの状態を一切触らない純関数にしてあるのは、<see cref="CollectAsync"/>から
    /// <c>Task.Run</c>でスレッドプール上で呼ぶため。判断に使う設定・モードは呼び出し側が
    /// UIスレッドで読んで<paramref name="syntaxEnabled"/>へ畳んでから渡す。
    /// </summary>
    /// <param name="text">10.3形式の出力テキスト全文。</param>
    /// <param name="syntaxEnabled">シンタックス着色を行うか（設定と収集モードから決める）。</param>
    private static IReadOnlyList<PreviewLine> BuildPreviewLines(string text, bool syntaxEnabled)
    {
        var rawLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var shown = Math.Min(rawLines.Length, MaxPreviewLines);
        var lines = new List<PreviewLine>(shown + 1);

        if (!syntaxEnabled)
        {
            for (var i = 0; i < shown; i++) lines.Add(new PreviewLine(rawLines[i], Array.Empty<SyntaxToken>()));
            AppendTruncationNotice(lines, rawLines.Length, shown);
            return lines;
        }

        string? extension = null;
        var buffer = new List<string>();
        for (var i = 0; i < shown; i++)
        {
            var line = rawLines[i];
            var match = FileHeaderPattern.Match(line);
            if (match.Success)
            {
                FlushPreviewSection(lines, extension, buffer);
                extension = Path.GetExtension(match.Groups["path"].Value);
                lines.Add(new PreviewLine(line, Array.Empty<SyntaxToken>()));
            }
            else
            {
                buffer.Add(line);
            }
        }
        FlushPreviewSection(lines, extension, buffer);
        AppendTruncationNotice(lines, rawLines.Length, shown);
        return lines;
    }

    /// <summary>
    /// <see cref="MaxPreviewLines"/>で畳んだ場合に、その旨を末尾の1行として明示する。
    /// 「プレビューに出ていない ＝ 出力にも入っていない」と誤解されると、必要なファイルを
    /// 足そうとして選択をやり直すといった無駄な操作を招くため、コピー・保存の内容には
    /// 全文が含まれることをはっきり書く。
    /// </summary>
    private static void AppendTruncationNotice(List<PreviewLine> lines, int totalLines, int shownLines)
    {
        if (totalLines <= shownLines) return;
        lines.Add(new PreviewLine(
            $"…（プレビューの表示はここまでの{shownLines:N0}行です。コピー・ファイル保存には残り{totalLines - shownLines:N0}行も含まれます）",
            Array.Empty<SyntaxToken>()));
    }

    /// <summary>直前のファイル見出しから現在行までの区間（1ファイル分の本文＋コードフェンス行）をトークン化して積む。</summary>
    private static void FlushPreviewSection(List<PreviewLine> lines, string? extension, List<string> buffer)
    {
        if (buffer.Count == 0) return;

        var rule = extension is null ? null : SyntaxLexer.RuleForExtension(extension);
        if (rule is null)
        {
            foreach (var line in buffer) lines.Add(new PreviewLine(line, Array.Empty<SyntaxToken>()));
            buffer.Clear();
            return;
        }

        var lexer = new SyntaxLexer(rule);
        var scanned = lexer.Scan(buffer);
        for (var i = 0; i < buffer.Count; i++)
        {
            var tokens = scanned && !lexer.IsDisabled ? lexer.TokenizeLine(i, buffer[i]) : Array.Empty<SyntaxToken>();
            lines.Add(new PreviewLine(buffer[i], tokens));
        }
        buffer.Clear();
    }

    // ---- 課題2: ファイルごとの3状態選択・フォルダ単位の一括切替 ----

    /// <summary>
    /// 3状態のサイクル順は「内容も出す→構成だけ→出さない→(内容も出す)」。フォルダが中間状態
    /// （配下の状態が混在＝null）のときは、次の値へ進めるのではなく必ず「内容も出す」へ戻す。
    /// これは「中間状態はユーザーが選べる値ではなく、あくまで配下の状態から自動的に決まる
    /// 表示専用の状態」という要件のためで、混在フォルダをクリックするたびに一貫して
    /// 「配下をまとめて内容ありへ揃える」という分かりやすい1操作にする狙いがある。
    /// </summary>
    private static ContextFileState NextState(ContextFileState? current) => current switch
    {
        ContextFileState.Full => ContextFileState.StructureOnly,
        ContextFileState.StructureOnly => ContextFileState.Hidden,
        ContextFileState.Hidden => ContextFileState.Full,
        null => ContextFileState.Full,
        _ => ContextFileState.Full,
    };

    private void CycleState(ContextFileNodeViewModel node)
    {
        if (node.IsExcluded) return;

        var next = NextState(node.State);
        if (node.IsDirectory)
        {
            ApplyStateRecursive(node, next);
        }
        else
        {
            node.State = next;
        }

        RecomputeDirectoryStates();
        UpdateApproxTokenEstimate();
        _persistTimer.Restart();
    }

    /// <summary>
    /// フォルダの3状態を配下の非除外ファイル・非除外サブフォルダへ再帰的に適用する
    /// （要件: フォルダのチェックを操作すると配下が一括で切り替わる。除外済みファイルは対象外）。
    /// ツリーは実ファイルシステムから生成される真の木であり循環参照は理論上発生しないが、
    /// 想定外のデータ破損時に無限再帰へ陥らないよう深さの上限で打ち切る（要件: 再帰更新が
    /// 無限ループしないようガードを入れる）。
    /// </summary>
    private void ApplyStateRecursive(ContextFileNodeViewModel node, ContextFileState state, int depth = 0)
    {
        if (depth > 256) return;

        if (!node.IsDirectory)
        {
            if (!node.IsExcluded) node.State = state;
            return;
        }

        if (node.IsExcluded) return; // 除外フォルダは配下を走査していないため子を持たない
        if (!_childrenByPath.TryGetValue(node.RelativePath, out var children)) return;
        foreach (var child in children) ApplyStateRecursive(child, state, depth + 1);
    }

    /// <summary>
    /// 全ディレクトリの状態を、配下ファイル・配下サブディレクトリの集計から再計算する
    /// （要件: 子の変更が祖先フォルダへ即座に反映される）。IndentLevelの深い順（葉に近い順）に
    /// 処理することで、サブディレクトリの集計値を使って親ディレクトリを計算できる。
    ///
    /// 【ルート（「すべて」行）を確実に最後に計算するための並び替え】
    /// ルートはIndentLevel=0で、ルート直下の実ディレクトリ（同じくIndentLevel=0）と同じ階層に
    /// 並ぶ。<c>OrderByDescending</c>単体（IndentLevelだけをキーにした降順）では、同順位
    /// （IndentLevel=0同士）の要素は.NETのOrderByが安定ソートであることに従い、Files内での
    /// 元の並び順のまま並ぶ。ルートはFilesの先頭（インデックス0）に入っているため、これでは
    /// ルート直下の実ディレクトリより「先に」ルートが計算されてしまい、まだ今回のサイクルで
    /// 更新されていない（1サイクル古い）実ディレクトリの状態を拾って誤集計する
    /// （実例: lib/nested/deep.pyを変更した直後、libディレクトリ自身がこのループ内で
    /// まだStructureOnlyへ更新される前にルートがlibの古いFull値を読んでしまい、実際には
    /// 混在しているのにルートがFullのまま、という食い違いが起こり得る。
    /// ContextCollectViewModelTests「ルート行の集計は同じ階層の実ディレクトリより後に計算される」
    /// で固定している）。
    /// そのため<c>ThenBy(f => f.IsRoot)</c>で明示的なタイブレークを加え、同じIndentLevelの
    /// 中では非ルート（false=0）を先に、ルート（true=1）を必ず最後に回す。これでルートは
    /// 常に自分より浅い階層が存在しない＝最後のティアで、かつそのティア内でも他の全項目より
    /// 後に計算されることが保証される。
    /// </summary>
    private void RecomputeDirectoryStates()
    {
        foreach (var dir in Files.Where(f => f.IsDirectory && !f.IsExcluded)
                     .OrderByDescending(f => f.IndentLevel)
                     .ThenBy(f => f.IsRoot))
        {
            dir.State = AggregateChildState(dir);
        }
    }

    /// <summary>
    /// 配下の非除外ファイル・非除外サブディレクトリの状態から集計する。全部一致なら同じ値、
    /// 対象が1件も無ければ既定表示として<see cref="ContextFileState.Full"/>（空フォルダは
    /// 実害が無いため）、状態が混在するならnull（中間状態）を返す。
    /// </summary>
    private ContextFileState? AggregateChildState(ContextFileNodeViewModel dir)
    {
        if (!_childrenByPath.TryGetValue(dir.RelativePath, out var children)) return ContextFileState.Full;

        ContextFileState? aggregate = null;
        var hasTarget = false;
        foreach (var child in children)
        {
            if (child.IsExcluded) continue;
            var childState = child.State; // ファイルは3値、サブフォルダは直前に計算済みの集計値
            if (childState is null) return null; // 子が既に混在／除外扱いなら親も混在

            if (!hasTarget)
            {
                aggregate = childState;
                hasTarget = true;
            }
            else if (aggregate != childState)
            {
                return null;
            }
        }

        return hasTarget ? aggregate : ContextFileState.Full;
    }

    /// <summary>相対パス→直下の子ノード一覧を作り直す。RefreshAsyncでFilesを作り直すたびに呼ぶ。</summary>
    private void RebuildChildrenMap()
    {
        _childrenByPath = new Dictionary<string, List<ContextFileNodeViewModel>>(StringComparer.Ordinal);
        foreach (var node in Files)
        {
            // ルート行（RelativePath=""）自身は誰の子でもない（あくまでツリーの最上位）。
            // ParentPathOf("")は空文字列を返す実装のため、ここで弾かないとルートが
            // "自分自身の子"として_childrenByPath[""]へ紛れ込んでしまう
            // （AggregateChildState(root)がルートを自分の子として数えて無限に混在扱いになる、
            // ApplyStateRecursive(root)が自分自身を再度辿るといった事故につながる）。
            if (node.IsRoot) continue;

            var parent = ParentPathOf(node.RelativePath);
            if (!_childrenByPath.TryGetValue(parent, out var list))
            {
                list = new List<ContextFileNodeViewModel>();
                _childrenByPath[parent] = list;
            }
            list.Add(node);
        }
    }

    private static string ParentPathOf(string relativePath)
    {
        var idx = relativePath.LastIndexOf('/');
        return idx < 0 ? string.Empty : relativePath[..idx];
    }

    /// <summary>
    /// 実ファイルを読まず、走査時に取得済みのSizeBytesから概算トークン数を出す。フォルダの
    /// 一括切替など選択操作のたびに全ファイルを読み直すと大規模プロジェクトで重くなるための
    /// 近似（バイト数を文字数の近似として扱う。正確な値は「プレビュー」「コピー」「保存」実行時に
    /// 実際の文字数から再計算される）。課題3の「既定オンで巨大になりがち」に対する注意喚起
    /// （WarnIfDefaultSelectionIsLarge）にも使う。
    ///
    /// 課題（バグ2）: 以前はここが選択ファイルのバイト数だけしか数えておらず、実際の出力に
    /// 必ず含まれる構成ツリー分をまったく計算に入れていなかった（実機で確認済み。「プレビュー」を
    /// 押す前は7件、押した後は125件と約18倍ずれていた）。特に全ファイルを「構成だけ」に
    /// した場合はtotalBytesがほぼ0になる一方、実際の出力には構成ツリーの分だけ確実に文字数が
    /// 生じるため、ずれが最大になる。構成ツリーが出力に含まれるモード（TreeOnly・
    /// TreeAndSelected）のときは、EstimateTreeSectionCharsで見積もった概算文字数を合算する。
    /// </summary>
    private void UpdateApproxTokenEstimate()
    {
        var fullPaths = new HashSet<string>(
            Files.Where(f => f is { IsDirectory: false, IsExcluded: false, State: ContextFileState.Full }).Select(f => f.RelativePath),
            StringComparer.OrdinalIgnoreCase);

        var totalBytes = 0L;
        foreach (var node in _lastScan)
        {
            if (!node.IsDirectory && fullPaths.Contains(node.RelativePath)) totalBytes += node.SizeBytes;
        }

        var treeChars = IncludesTreeInEstimate(_selectedMode) ? EstimateTreeSectionChars() : 0;

        // 依頼の観点（チップ）の文も出力の先頭近くに入るので、概算に含める（何も選んでいなければ0）。
        var workbookChars = BuildWorkbookInfoText().Length + BuildRibbonText().Length;
        var focusChars = BuildFocusText().Length;

        EstimatedTokens = TokenEstimator.EstimateLength(totalBytes, _settings.Context.TokenRatio)
            + TokenEstimator.EstimateLength(treeChars, _settings.Context.TokenRatio)
            + TokenEstimator.EstimateLength(workbookChars, _settings.Context.TokenRatio)
            + TokenEstimator.EstimateLength(focusChars, _settings.Context.TokenRatio);
        ExceedsWarnThreshold = EstimatedTokens > TokenWarnThreshold;

        // 状況の文に出ているトークン数も、この値に合わせる（SetSizeStatus のコメント参照）。
        RefreshSizeStatus();
    }

    /// <summary>ContextCollector.CollectAsync内のIncludesTreeと同じ判定（構成ツリーを出力に含むモードか）。</summary>
    private static bool IncludesTreeInEstimate(ContextMode mode) => mode is ContextMode.TreeOnly or ContextMode.TreeAndSelected;

    /// <summary>
    /// 実際に出力される構成ツリー部分（概要見出し＋フェンス＋ツリー本文）の概算文字数。
    /// <see cref="ContextCollector"/>のBuildTreeTextと同じ整形（インデント幅2・ディレクトリの
    /// "/"・除外ディレクトリの畳み込み・各種注記文言）を簡略化してなぞり、行ごとの概算文字数を
    /// 積み上げる。実ファイルを読まないため厳密な一致は狙わないが、実際の出力と桁が変わる
    /// ほどのずれは出さないことを目的とする。
    /// </summary>
    private int EstimateTreeSectionChars()
    {
        const int perLineOverhead = 3; // 改行・区切り分の概算
        const int overviewAndFenceOverhead = 220; // 概要見出し・生成日時等・```text/```フェンスの概算

        var chars = overviewAndFenceOverhead;
        foreach (var node in Files)
        {
            // ルート（「すべて」行）はUI一覧だけの仮想行で、ContextCollector.BuildTreeTextが
            // 実際に生成する構成ツリーには一切現れない（ツリーは常にプロジェクト直下の
            // ノードから書き出され、ルート自身の行は無い）。ここで数えてしまうと、以前
            // 「プレビューを押す前は7件、押した後は125件と約18倍ずれていた」不具合（課題バグ2）
            // の再発になる（このメソッドは実出力の鏡写しであるべきという同不具合修正の方針を
            // 参照）。RootNode.RelativePathが空文字である点を目印に確実に飛ばす。
            if (node.IsRoot) continue;

            // 「出さない」（Hidden）は非除外ファイルに限りツリーから完全に除かれる
            // （BuildTreeTextのhiddenPaths判定と同じ。全滅したフォルダの畳み込みまでは追わない簡略化）。
            if (!node.IsExcluded && !node.IsDirectory && node.State == ContextFileState.Hidden) continue;

            chars += node.IndentLevel * 2 + node.DisplayName.Length + perLineOverhead;
            if (node.IsDirectory)
            {
                chars += 1; // "/"
                if (node.IsExcluded) chars += 20; // "  （N ファイル、内容は非出力）" 相当の概算
            }
            else if (node.IsExcluded)
            {
                chars += (node.ExcludeReason?.Length ?? 0) + 10; // "  (理由・内容は非出力)" 相当
            }
            else if (_selectedMode == ContextMode.TreeAndSelected && node.State != ContextFileState.Full)
            {
                chars += 14; // "  (構成のみ・内容は省略)" 相当
            }
        }
        return chars;
    }

    /// <summary>
    /// 課題3: 既定は全部「内容も出す」のため、大規模プロジェクトでは開いた直後から推定
    /// トークン数が目安を超えることがある。黙って気付けないままにせず、フォルダ単位で
    /// 「構成だけ」へ切り替えるよう一言添える（拒否ではなく助言。<see cref="BuildSizeAdvice"/>
    /// のコメント参照）。
    /// </summary>
    private void WarnIfDefaultSelectionIsLarge()
    {
        if (!ExceedsWarnThreshold) return;
        // 目安以下になったら（フォルダを「構成だけ」にした等）、助言は要らないので文ごと消す。
        SetSizeStatus(() => ExceedsWarnThreshold
            ? $"既定ですべてのファイルの内容を含めています。{BuildSizeAdvice()}"
            : null);
    }

    // ---- 追加要件: プロジェクトごとのチェック状態（3状態）の永続化 ----

    /// <summary>
    /// 保存済みの3状態（既定=内容も出す から外れたものだけの差分）を復元する。記録された
    /// パスが現存しない、または値を解釈できない場合は無視し、次回以降のために掃除する。
    /// </summary>
    private async Task ApplyPersistedStatesAsync()
    {
        var stored = _project.Overrides.ContextFileStates;
        if (stored.Count == 0) return;

        var nodesByPath = Files.Where(f => !f.IsDirectory && !f.IsExcluded)
            .ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);

        var hasStale = false;
        foreach (var (path, rawState) in stored)
        {
            // 要件F: ロックファイルは既定がFullではなくStructureOnlyのため、"Full"という
            // 記録（＝ユーザーが手でオンへ戻した）も有効な非既定値としてそのまま適用する
            // （PersistFileStatesAsyncのDefaultStateFor参照）。
            if (nodesByPath.TryGetValue(path, out var node) && Enum.TryParse<ContextFileState>(rawState, out var state))
            {
                node.State = state;
            }
            else
            {
                hasStale = true;
            }
        }

        if (hasStale)
        {
            // 記録済みだが現存しない／解釈できないパスをここで一度だけ掃除する
            // （要件: 記録されたパスがもう存在しない場合は無視し、集合からも掃除する）。
            await PersistFileStatesAsync().ConfigureAwait(true);
        }
    }

    private void OnPersistTick()
    {
        _persistTimer.Stop();
        _ = PersistFileStatesAsync();
    }

    /// <summary>
    /// 既定の状態から外れているファイルの状態だけをプロジェクトへ保存する（差分方式）。
    /// 「既定」はファイルごとに<see cref="DefaultStateFor"/>で決まる（通常はFull、要件Fの
    /// ロックファイルだけはStructureOnyが既定）。ロックファイルをユーザーが手でFullへ
    /// 戻した場合、それはロックファイルにとっての非既定値のため、Fullであっても記録される。
    /// </summary>
    private async Task PersistFileStatesAsync()
    {
        var nonDefault = Files
            .Where(f => f is { IsDirectory: false, IsExcluded: false } && f.State is not null
                        && f.State.Value != DefaultStateFor(f.RelativePath))
            .ToDictionary(f => f.RelativePath, f => f.State!.Value.ToString(), StringComparer.OrdinalIgnoreCase);

        // 【実機不具合の修正】以前は「LoadAsync → _project（画面を作った時点のスナップショット）で
        // 該当行を丸ごと差し替え → SaveAsync」としていた。_projectは古いNextRevision・LastAppliedAt
        // などを持ったままなので、チェック状態を変えるたびに（デバウンス後に）適用で進んだ
        // 履歴番号を巻き戻してしまった。EPSEnhanceの実機ログでは、r42まで適用したあとにこの保存が
        // 走って次の適用が再びr36になり、r36〜r42が2つずつできた（同じ番号でタイムスタンプ違いの
        // バックアップフォルダ。RevisionStore.ListAsyncは番号ごとに1件へまとめるため片方が履歴から
        // 見えなくなり、「ここまで戻す」の対象も取り違えうる）。
        // 変えたいのは Overrides.ContextFileStates だけなので、ProjectStore.UpdateAsync で
        // 「読み込み → このフィールドだけ差し替え → 保存」をゲートの中で不可分に行う。
        // 他のフィールドは常にその時点の最新値のまま残り、他の操作の結果を巻き戻さない。
        var result = await _projectStore.UpdateAsync(
                _project.Id,
                p => p with { Overrides = p.Overrides with { ContextFileStates = nonDefault } })
            .ConfigureAwait(true);

        // 画面側のスナップショットも保存結果（最新値）へ揃える。揃えないと、次に_projectを
        // 参照する処理（走査・出力）が古いNextRevision等を見続けてしまう。IsDisconnectedは
        // 保存しない実行時だけの値（ProjectStore.SaveCoreAsync）なので、手元の値を引き継ぐ。
        if (result.IsSuccess) _project = result.Value with { IsDisconnected = _project.IsDisconnected };
    }

    /// <summary>
    /// 指定ファイルの既定の3状態選択。要件F: ロックファイル（<see cref="ContextCollector.IsLockFileForInitialUncheck"/>）
    /// は「構成だけ」が既定、それ以外は「内容も出す」が既定（要件B）。
    /// </summary>
    private static ContextFileState DefaultStateFor(string relativePath)
        => ContextCollector.IsLockFileForInitialUncheck(relativePath) ? ContextFileState.StructureOnly : ContextFileState.Full;

    private async Task AddExcludeAsync()
    {
        var pattern = _newExcludePattern.Trim();
        if (string.IsNullOrEmpty(pattern) || ExtraExcludes.Contains(pattern)) return;

        ExtraExcludes.Add(pattern);
        NewExcludePattern = string.Empty;
        await PersistOverridesAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task RemoveExcludeAsync(string? pattern)
    {
        if (pattern is null || !ExtraExcludes.Remove(pattern)) return;
        await PersistOverridesAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task PersistOverridesAsync()
    {
        // PersistFileStatesAsyncと同じ理由（古いスナップショットでの丸ごと上書きが履歴番号を
        // 巻き戻した実機不具合）で、変更するのはExcludesだけにする。
        var excludes = ExtraExcludes.ToArray();
        var result = await _projectStore.UpdateAsync(
                _project.Id,
                p => p with { Overrides = p.Overrides with { Excludes = excludes } })
            .ConfigureAwait(true);
        if (result.IsSuccess) _project = result.Value with { IsDisconnected = _project.IsDisconnected };
    }

    /// <summary>収集モードの選択肢1件。</summary>
    public sealed record ModeOption(string Label, ContextMode Mode);

    /// <summary>差分のみモード用のリビジョン選択肢1件。</summary>
    public sealed record RevisionOption(int Revision, string Summary)
    {
        public string DisplayText => $"r{Revision} — {Summary}";
    }

    /// <summary>8.6: 出力プレビューの1行。<see cref="Graft.Views.CodeLineControl"/> にそのまま束縛する。</summary>
    public sealed record PreviewLine(string Text, IReadOnlyList<SyntaxToken> Tokens);
}

/// <summary>ファイルツリー1行分の3状態選択を保持する。</summary>
public sealed class ContextFileNodeViewModel : ObservableObject
{
    private ContextFileState? _state;

    public ContextFileNodeViewModel(ContextFileNode node)
        : this(node.RelativePath, node.IsDirectory, node.IsExcluded, node.ExcludeReason, displayNameOverride: null)
    {
    }

    /// <summary>
    /// 「すべて」行（プロジェクトルート、<see cref="ContextCollectViewModel.Files"/>の先頭に
    /// 混ぜて入れる1件）専用のファクトリ。
    ///
    /// 【なぜ通常のコンストラクタを直接使わずファクトリを分けたか】
    /// 通常のコンストラクタは<see cref="ContextFileNode"/>（実走査結果の1ノード）を受け取る
    /// 前提で、DisplayNameを「RelativePathの末尾（最後の'/'より後ろ）」から機械的に導出する。
    /// ルートのRelativePathは""（空文字）で、この導出式にそのまま通すとDisplayNameも""に
    /// なってしまい、一覧の見出しとして意味を成さない。ルート専用の分岐をコンストラクタ内へ
    /// if文で埋め込むより、「ルートは特別な1行」であることをファクトリの存在自体で示し、
    /// 通常経路（ContextFileNodeからの生成）のロジックには一切触れないほうが安全と判断した。
    ///
    /// IsExcluded=falseで固定しているのは、ルート行そのものは走査結果に存在しない
    /// （除外規則の対象になり得ない）架空の行のため。
    /// </summary>
    public static ContextFileNodeViewModel CreateRoot()
        => new(relativePath: string.Empty, isDirectory: true, isExcluded: false, excludeReason: null, displayNameOverride: "すべて");

    private ContextFileNodeViewModel(string relativePath, bool isDirectory, bool isExcluded, string? excludeReason, string? displayNameOverride)
    {
        RelativePath = relativePath;
        IsDirectory = isDirectory;
        IsExcluded = isExcluded;
        ExcludeReason = excludeReason;
        // ルートかどうかは「CreateRootから作られたか」で一意に決まる（displayNameOverrideを
        // 渡すのはCreateRootだけ）。RelativePath==""でも判定できなくはないが、そちらは
        // 「たまたま空文字パスだったから」に見えてしまい、意図（ルートという特別な行である
        // こと）が読み手に伝わりにくい。IsRootという専用フラグで明示する。
        IsRoot = displayNameOverride is not null;
        IndentLevel = relativePath.Count(c => c == '/');
        var nameStart = relativePath.LastIndexOf('/') + 1;
        DisplayName = displayNameOverride ?? relativePath[nameStart..];

        // 課題3: 既定は全部「内容も出す」。ディレクトリの初期値は、ContextCollectViewModelが
        // RefreshAsync完了時にRecomputeDirectoryStatesで配下ファイルの集計へ必ず上書きするため、
        // ここではFullのままにしておけば十分。除外ファイル・除外ディレクトリは選択の対象外
        // のため常にnull（「対象外」を表す）。
        // 要件F: ただしpackage-lock.json等のロックファイルだけは「構成だけ」を初期値にする
        // （中身は大半がAIにとって無価値なうえ数万行に及ぶこともあり、既定でトークンを
        // 浪費させないため）。チェックボックス自体は有効なままなのでユーザーが手でオンにできる。
        // ルート行（RelativePath=""）はPath.GetFileName("")が""を返すためIsLockFileForInitialUncheck
        // には該当せず、IsDirectory=true経由でFullになる（狙いどおり）。
        _state = IsExcluded ? null
            : IsDirectory ? ContextFileState.Full
            : ContextCollector.IsLockFileForInitialUncheck(RelativePath) ? ContextFileState.StructureOnly
            : ContextFileState.Full;
    }

    public string RelativePath { get; }
    public bool IsDirectory { get; }
    public bool IsExcluded { get; }
    public string? ExcludeReason { get; }

    /// <summary>
    /// 「すべて」行（プロジェクトルート）かどうか。<see cref="CreateRoot"/>で作られた1件だけが
    /// trueになる。RebuildChildrenMap（自分自身を子として数えない）・RecomputeDirectoryStates
    /// （ルートを必ず最後に計算するタイブレーク）・EstimateTreeSectionChars（実出力に存在しない
    /// ルート行を数えない）・DisplayIndentLevel（表示インデントを1段深くしない）で使う。
    /// </summary>
    public bool IsRoot { get; }

    public int IndentLevel { get; }
    public string DisplayName { get; }

    /// <summary>
    /// 一覧表示用のインデント段数。<see cref="IndentLevel"/>そのものは変更しない
    /// （RecomputeDirectoryStatesの深い順ソート・EstimateTreeSectionChartsの字下げ再現の両方が
    /// IndentLevelの値そのものに依存しているため、計算用の値と表示用の値は切り分ける）。
    ///
    /// ルート直下の実ノードはIndentLevel=0で、ルート自身（IndentLevel=0）と同じ深さになって
    /// しまい、見た目上「ルートの兄弟」に見えて「ルートの配下」に見えない。表示上だけ実ノードを
    /// 1段深く見せることで、ツリーとして自然な形にする。
    /// </summary>
    public int DisplayIndentLevel => IsRoot ? 0 : IndentLevel + 1;

    private bool _showFullPath;

    /// <summary>
    /// ファイル名の絞り込み中に、この行を「相対パスつきの平らな行」として見せているか。
    ///
    /// 【なぜ行ごとのフラグか（一覧の見た目の定義を1箇所に保つ）】
    /// 絞り込み中は、ツリーのインデント付きの名前ではなく、フォルダ名を含む相対パスで並べる
    /// （同名のファイルが別フォルダに複数あっても見分けられるように）。ツリー用と絞り込み用で
    /// ListBoxやItemTemplateを2つ持つと、アイコンの束ね方の定義が2箇所に分かれる（
    /// ContextCollectWindow.axamlの「すべて」行のコメントと同じ理由で避けている）。
    /// そこで同じテンプレートのまま、表示する文字列とインデントだけをこのフラグで切り替える。
    /// ViewModel側（<see cref="ContextCollectViewModel"/>）が絞り込みの適用・解除のたびに、
    /// 一致した行にだけ立て、外れた行から下ろす。
    /// </summary>
    public bool ShowFullPath
    {
        get => _showFullPath;
        set
        {
            if (!SetProperty(ref _showFullPath, value)) return;
            OnPropertyChanged(nameof(RowText));
            OnPropertyChanged(nameof(RowToolTip));
            OnPropertyChanged(nameof(RowIndentLevel));
            OnPropertyChanged(nameof(AutomationLabel));
        }
    }

    /// <summary>一覧に出す文字列。通常は名前だけ、絞り込み中は相対パス。</summary>
    public string RowText => _showFullPath ? RelativePath : DisplayName;

    /// <summary>
    /// 一覧の行のツールチップ。長い名前が省略されたときに全体を読めるようにするためのもの
    /// （通常は名前、絞り込み中は相対パス）。
    /// </summary>
    public string RowToolTip => RowText;

    /// <summary>一覧のインデント段数。絞り込み中は平らに並べるので 0。</summary>
    public int RowIndentLevel => _showFullPath ? 0 : DisplayIndentLevel;

    /// <summary>
    /// 3状態選択。ファイルは常に具体的な値（Full/StructureOnly/Hidden）を持ち、ディレクトリは
    /// 配下の非除外ファイル・非除外サブディレクトリの集計結果を持つ（全部一致なら同じ値、
    /// 混在するならnull=中間状態。<see cref="ContextCollectViewModel"/>のRecomputeDirectoryStates
    /// が計算する）。除外ファイル・除外ディレクトリは選択の対象外のため常にnull。
    /// </summary>
    public ContextFileState? State
    {
        get => _state;
        set
        {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(StateLabel));
            OnPropertyChanged(nameof(ToggleToolTip));
            OnPropertyChanged(nameof(AutomationLabel));
            OnPropertyChanged(nameof(IsFull));
            OnPropertyChanged(nameof(IsStructureOnly));
            OnPropertyChanged(nameof(IsHidden));
            OnPropertyChanged(nameof(IsMixed));
        }
    }

    /// <summary>状態を表す短い日本語ラベル。ツールチップ・読み上げに使う。</summary>
    public string StateLabel => State switch
    {
        ContextFileState.Full => "内容も出す",
        ContextFileState.StructureOnly => "構成だけ",
        ContextFileState.Hidden => "出さない",
        null => IsDirectory ? "混在（配下の状態が一致していません）" : "対象外",
        _ => "",
    };

    // XAML側は「Classes文字列プロパティへの直接バインド」ができないため、状態ごとの
    // bool発火に分解している（ExplorerView.axamlのlocal|IconGlyph.treeIcon.excludedと同じ考え方。
    // Window.StylesでClasses.xxxごとにアイコンのData/Strokeを切り替える）。
    public bool IsFull => State == ContextFileState.Full;
    public bool IsStructureOnly => State == ContextFileState.StructureOnly;
    public bool IsHidden => State == ContextFileState.Hidden;
    /// <summary>フォルダの配下状態が混在している「中間状態」。ファイルでは常にfalse。</summary>
    public bool IsMixed => State is null && !IsExcluded;

    /// <summary>
    /// 3状態切替ボタンのツールチップ文言。通常の行は<see cref="StateLabel"/>のみ（既存どおり）。
    /// ルート行だけは、これが何を表す行なのか（プロジェクト全体の一括切替）が他の行の見た目
    /// からだけでは伝わらないため、一言添える。ContextCollectWindow.axamlのListBox.ItemTemplate
    /// を実ノードと共有する設計上、行ごとに個別のHelpTipを出し分けられない（HelpTip.Standard/
    /// Detailedは仮想化されたListBoxItemの1件ずつには付けられず、静的な見出し・ListBox単位でしか
    /// 使えない）ため、ルート行の説明は代わりにここ（ToolTip.Tip。ホバーで出る標準ツールチップ）と
    /// AutomationLabel、および見出し・ListBox自体のHelpTipへの追記で補っている。
    /// </summary>
    public string ToggleToolTip => IsRoot ? $"すべて（プロジェクト全体）: {StateLabel}" : StateLabel;

    /// <summary>8.14: スクリーンリーダー向けの読み上げ文言。種別・除外理由・現在の状態を含める。</summary>
    public string AutomationLabel => IsExcluded
        ? $"{(IsDirectory ? "フォルダ" : "ファイル")} {RowText}（除外: {ExcludeReason}）"
        : IsRoot
            ? $"すべて（プロジェクト全体、{StateLabel}）"
            : $"{(IsDirectory ? "フォルダ" : "ファイル")} {RowText}（{StateLabel}）";
}
