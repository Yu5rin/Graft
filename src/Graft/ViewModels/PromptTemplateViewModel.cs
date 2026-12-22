using System.Collections.ObjectModel;
using Graft.Core;
using Graft.Features;
using Graft.Infra;
using Graft.Platform;

namespace Graft.ViewModels;

/// <summary>
/// 仕様書4.8のプロンプトテンプレート管理を担う。テンプレートの追加・編集・削除、
/// プロジェクトごとの既定テンプレート紐づけ、テンプレート名の右に表示する推定トークン数
/// （<see cref="TokenEstimator"/> と <see cref="PromptTemplateRenderer"/> を使用）、
/// 初回用／継続用トグル（4.8.1）でのコピー操作をまとめて提供する。
/// </summary>
public sealed class PromptTemplateViewModel : ObservableObject
{
    private readonly PromptTemplateStore _templateStore;
    private readonly ProjectStore _projectStore;
    private readonly ContextCollector _collector;
    private readonly PromptTemplateRenderer _renderer;
    private readonly RevisionStore _revisionStore;
    private readonly IDialogService _dialogService;
    private readonly IUiServices _ui;

    private Settings _settings;
    private Project? _selectedProject;
    private TemplateEntry? _selectedTemplate;
    private bool _isContinuationMode;
    private bool _isBusy;
    private string? _statusMessage;
    private GraftIssue? _errorIssue;

    // templates.json への書き込みを1本に並べる。自動保存は欄を離れるたびに始まるので、前の書き込みが
    // 終わる前に次が来ることがある。並べたうえで「書く内容はゲートの中で組み立てる」ことで、
    // 後から書く回が必ず前の回の結果を含み、古い内容で上書きしないようにする。
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public PromptTemplateViewModel(
        AppPaths appPaths, ProjectStore projectStore, IDialogService dialogService, Settings initialSettings, IUiServices ui)
    {
        ArgumentNullException.ThrowIfNull(appPaths);
        _projectStore = projectStore ?? throw new ArgumentNullException(nameof(projectStore));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _settings = initialSettings ?? throw new ArgumentNullException(nameof(initialSettings));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _templateStore = new PromptTemplateStore(appPaths);
        _collector = new ContextCollector(appPaths);
        _renderer = new PromptTemplateRenderer(_collector);
        _revisionStore = new RevisionStore(appPaths);

        Templates = new ObservableCollection<TemplateEntry>();
        Projects = new ObservableCollection<Project>();

        AddCommand = new AsyncRelayCommand(AddAsync, context: "テンプレートの追加");
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => _selectedTemplate is { IsBuiltIn: false }, context: "テンプレートの削除");
        DuplicateCommand = new AsyncRelayCommand(DuplicateAsync, () => _selectedTemplate is not null, context: "テンプレートの複製");
        CopyCommand = new AsyncRelayCommand(CopyAsync, () => _selectedProject is not null, context: "テンプレートのコピー");
        SetAsProjectDefaultCommand = new AsyncRelayCommand(
            SetAsProjectDefaultAsync, () => _selectedProject is not null && _selectedTemplate is not null,
            context: "プロジェクト既定テンプレートの設定");
    }

    public ObservableCollection<TemplateEntry> Templates { get; }

    public ObservableCollection<Project> Projects { get; }

    public AsyncRelayCommand AddCommand { get; }
    public AsyncRelayCommand DeleteCommand { get; }
    public AsyncRelayCommand DuplicateCommand { get; }
    public AsyncRelayCommand CopyCommand { get; }
    public AsyncRelayCommand SetAsProjectDefaultCommand { get; }

    public Project? SelectedProject
    {
        get => _selectedProject;
        set => SetProperty(ref _selectedProject, value, OnSelectedProjectChanged);
    }

    public TemplateEntry? SelectedTemplate
    {
        get => _selectedTemplate;
        set
        {
            var previous = _selectedTemplate;
            if (!SetProperty(ref _selectedTemplate, value, RaiseCommandStates)) return;
            LeaveEntry(previous);
        }
    }

    /// <summary>4.8.1: コピーボタンの初回用／継続用トグル。既定テンプレート2件の間を切り替える。</summary>
    public bool IsContinuationMode
    {
        get => _isContinuationMode;
        set => SetProperty(ref _isContinuationMode, value, OnContinuationModeChanged);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    /// <summary>8.8: 読み込み・保存失敗時のエラー（コード＋対処方法）。</summary>
    public GraftIssue? ErrorIssue
    {
        get => _errorIssue;
        private set => SetProperty(ref _errorIssue, value);
    }

    /// <summary>設定画面の他タブでSettingsが更新された際、トークン概算の比率を最新化するために呼ぶ。</summary>
    public async Task UpdateSettingsAsync(Settings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        await RecomputeEstimatesAsync().ConfigureAwait(true);
    }

    /// <summary>テンプレート一覧とプロジェクト一覧を読み込む。設定画面表示時に一度呼び出す。</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var loaded = await _templateStore.LoadAsync(ct).ConfigureAwait(true);
        ErrorIssue = loaded.Errors.FirstOrDefault();
        // 開き直しは「保存されている内容から始め直す」こと。先に選択を外すと、前の画面で破棄した
        // 入力が自動保存に乗らないよう、選択中の項目を黙って手放せる。
        _selectedTemplate = null;
        OnPropertyChanged(nameof(SelectedTemplate));
        Templates.Clear();
        foreach (var template in loaded.Value)
        {
            Templates.Add(new TemplateEntry(template));
        }

        var projects = await _projectStore.LoadAsync(ct).ConfigureAwait(true);
        Projects.Clear();
        foreach (var project in ProjectStore.Sort(projects.Value))
        {
            Projects.Add(project);
        }

        SelectedProject = Projects.FirstOrDefault();
        SelectedTemplate = Templates.FirstOrDefault();
        await RecomputeEstimatesAsync().ConfigureAwait(true);
    }

    private void OnSelectedProjectChanged()
    {
        if (_selectedProject is not null)
        {
            IsContinuationMode = _templateStore.ShouldUseContinuation(_selectedProject.Id, DateTimeOffset.Now);
        }
        RaiseCommandStates();
        _ = RecomputeEstimatesAsync();
    }

    private void OnContinuationModeChanged()
    {
        if (_selectedTemplate is null) return;
        if (_selectedTemplate.Id is not ("builtin-full" or "builtin-continuation")) return;
        var targetId = _isContinuationMode ? "builtin-continuation" : "builtin-full";
        var target = Templates.FirstOrDefault(e => e.Id == targetId);
        if (target is not null)
        {
            _selectedTemplate = target;
            OnPropertyChanged(nameof(SelectedTemplate));
        }
    }

    private async Task AddAsync()
    {
        var name = await _dialogService.PromptAsync("テンプレートの追加", "テンプレート名を入力してください。").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name)) return;

        var template = new PromptTemplate { Id = $"custom-{Guid.NewGuid():N}", Name = name, Body = string.Empty };
        var entry = new TemplateEntry(template);
        if (!await AddEntryAsync(entry, "追加").ConfigureAwait(true)) return;
        StatusMessage = "テンプレートを追加しました。本文を書くと、欄を離れたときに自動で保存します。";
    }

    /// <summary>
    /// 選んでいるテンプレート（組み込みでも自作でも）を、自作のテンプレートとして写す。
    /// 組み込みは読み取り専用なので、手を加えたいときの入口になる（観点のタブの「複製」と同じ）。
    /// </summary>
    private async Task DuplicateAsync()
    {
        if (_selectedTemplate is not { } source) return;
        var entry = new TemplateEntry(source.Source with
        {
            Id = $"custom-{Guid.NewGuid():N}",
            Name = source.Name + "（複製）",
            Body = source.Body,
            IsBuiltIn = false,
        });
        if (!await AddEntryAsync(entry, "複製").ConfigureAwait(true)) return;
        await RecomputeEstimatesAsync().ConfigureAwait(true);
        StatusMessage = $"「{source.Name}」を複製しました。";
    }

    private async Task<bool> AddEntryAsync(TemplateEntry entry, string operation)
    {
        Templates.Add(entry);
        if (!await PersistAsync(operation).ConfigureAwait(true))
        {
            // 書けなかったものを一覧に残すと、「追加された」ように見えて、設定を閉じると消える。
            Templates.Remove(entry);
            return false;
        }

        SelectedTemplate = entry;
        return true;
    }

    private async Task DeleteAsync()
    {
        if (_selectedTemplate is not { IsBuiltIn: false } entry) return;
        var confirmed = await _dialogService
            .ConfirmAsync("テンプレートの削除", $"テンプレート「{entry.Name}」を削除します。よろしいですか？", "削除する")
            .ConfigureAwait(true);
        if (!confirmed) return;

        var index = Templates.IndexOf(entry);
        Templates.Remove(entry);
        if (!await PersistAsync("削除").ConfigureAwait(true))
        {
            Templates.Insert(Math.Min(index, Templates.Count), entry);
            SelectedTemplate = entry;
            return;
        }

        SelectedTemplate = Templates.FirstOrDefault();
        StatusMessage = "テンプレートを削除しました。";
    }

    /// <summary>
    /// 自作テンプレート1件の打ちかけを保存する（欄を離れた・別の項目へ移った・画面を閉じる）。
    /// 変わっていなければ何もしない。書けたら（または書くものが無ければ）true。
    /// 編集欄の文字は書き換えない（カーソル位置が飛ばないように）。
    /// </summary>
    public async Task<bool> CommitAsync(TemplateEntry? entry)
    {
        if (entry is not { IsBuiltIn: false }) return true;

        await _saveGate.WaitAsync().ConfigureAwait(true);
        try
        {
            // 削除済み・読み直し済みの項目は書かない。変更の有無はゲートの中で見る（待つ間に保存されうる）。
            if (!Templates.Contains(entry) || !entry.IsDirty) return true;

            var updated = entry.Source with { Name = entry.Name, Body = entry.Body };
            if (!await WriteAsync(Templates.Select(e => ReferenceEquals(e, entry) ? updated : e.Source), "保存").ConfigureAwait(true))
            {
                entry.Problem = StatusMessage;
                return false;
            }

            entry.MarkSaved(updated);
            StatusMessage = "テンプレートを保存しました。";
        }
        finally
        {
            _saveGate.Release();
        }

        // 数え直しはファイルを集め直すので時間がかかる。保存の順番待ち（ゲート）の外で、待たずに行う
        // （待つと、画面を閉じる操作が大きいプロジェクトで数秒止まる）。
        _ = SafeHandler.RunAsync("トークン数の見積もり", RecomputeEstimatesAsync);
        return true;
    }

    /// <summary>画面を閉じる前に、打ちかけをすべて保存する。書けずに残った項目を返す。</summary>
    public async Task<IReadOnlyList<TemplateEntry>> FlushAsync()
    {
        foreach (var entry in Templates.Where(e => !e.IsBuiltIn).ToList())
        {
            await CommitAsync(entry).ConfigureAwait(true);
        }
        return Templates.Where(e => e.IsDirty).ToList();
    }

    private void LeaveEntry(TemplateEntry? previous)
    {
        if (previous is null || !previous.IsDirty) return;
        _ = SafeHandler.RunAsync("テンプレートの保存", () => CommitAsync(previous));
    }

    private async Task CopyAsync()
    {
        if (_selectedProject is null) return;
        var target = ResolveCopyTarget();
        if (target is null) return;
        // 画面に見えている文面をコピーするため、打ちかけがあれば先に保存する。
        if (!await CommitAsync(target).ConfigureAwait(true)) return;

        var rendered = await RenderForCopyAsync(_selectedProject, target).ConfigureAwait(true);
        if (!rendered.IsSuccess)
        {
            ErrorIssue = rendered.Errors.FirstOrDefault();
            return;
        }

        _ui.Clipboard.SetText(rendered.Value);
        _templateStore.RecordCopy(_selectedProject.Id, DateTimeOffset.Now);
        // メイン画面のコピー（PromptCopyViewModel）と同じく、コピーした文面の概算トークン数を添える。
        var copiedTokens = TokenEstimator.Estimate(rendered.Value, _settings.Context.TokenRatio);
        StatusMessage = $"「{target.Name}」（約{copiedTokens}トークン）をクリップボードへコピーしました。";
    }

    private async Task SetAsProjectDefaultAsync()
    {
        if (_selectedProject is null || _selectedTemplate is null) return;
        // HookSettingsViewModel.SaveAsyncと同じ理由で、リスト丸ごとの読み書きではなく
        // ProjectStore.UpdateAsyncで該当フィールドだけを最新の値に適用する
        // （読み込みから保存までの間に割り込んだ他の操作の結果を巻き戻さない）。
        var templateId = _selectedTemplate.Id;
        var updated = await _projectStore
            .UpdateAsync(_selectedProject.Id, p => p with { PromptTemplateId = templateId })
            .ConfigureAwait(true);
        if (!updated.IsSuccess) return;

        StatusMessage = $"「{_selectedProject.DisplayName}」の既定テンプレートを「{_selectedTemplate.Name}」に設定しました。";
    }

    private TemplateEntry? ResolveCopyTarget()
    {
        if (_selectedTemplate is null)
        {
            return Templates.FirstOrDefault(e => e.Id == (_isContinuationMode ? "builtin-continuation" : "builtin-full"));
        }
        return _selectedTemplate;
    }

    /// <summary>
    /// 「コピー」で実際にクリップボードへ入る文面を作る。コピーと推定トークン数の両方がこの1か所を通るので、
    /// 一覧の数字は「コピーしたときの文面」を数えたものになる。
    /// 直近の履歴の要約（<c>{{lastRevision}}</c>）と「選んだファイルも付ける」の設定は、メイン画面の依頼文の
    /// コピー（PromptCopyViewModel）と同じものを渡す。以前はここだけ要約を空・ファイル付けなしで
    /// 展開していたため、同じテンプレートでも画面によって文面と数字が食い違っていた。
    /// 選んだファイルそのもの（「ファイルを選ぶ」画面の選択）は設定画面からは分からないので含まれない。
    /// </summary>
    private async Task<GraftResult<string>> RenderForCopyAsync(Project project, TemplateEntry entry)
    {
        var request = new ContextRequest { Project = project, Settings = _settings, Mode = ContextMode.TreeAndSelected };
        var list = await _revisionStore.ListAsync(project.Id).ConfigureAwait(true);
        var lastRevision = list.IsSuccess ? list.Value.FirstOrDefault()?.Manifest.Summary : null;
        return await _renderer
            .RenderAsync(entry.Source, request, lastRevision, appendFilesIfAbsent: _settings.Context.AppendFilesToPrompt)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// 一覧の推定トークン数を、コピーされる文面（<see cref="RenderForCopyAsync"/>）で数え直す。
    /// プロジェクトが無い・展開に失敗したときは、ひな形そのものを数えた小さい数字を出すと
    /// 「展開後はずっと大きい」ことが隠れて数え方が食い違って見えるため、数えずに「未算出」にする。
    /// </summary>
    private async Task RecomputeEstimatesAsync()
    {
        if (_selectedProject is null)
        {
            foreach (var entry in Templates) entry.EstimatedTokens = TemplateEntry.NotEstimated;
            return;
        }

        IsBusy = true;
        try
        {
            // 展開を待つ間に追加・削除されても列挙が壊れないよう、写しを回す。
            foreach (var entry in Templates.ToList())
            {
                var rendered = await RenderForCopyAsync(_selectedProject, entry).ConfigureAwait(true);
                entry.EstimatedTokens = rendered.IsSuccess
                    ? TokenEstimator.Estimate(rendered.Value, _settings.Context.TokenRatio)
                    : TemplateEntry.NotEstimated;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<bool> PersistAsync(string operation)
    {
        await _saveGate.WaitAsync().ConfigureAwait(true);
        try
        {
            return await WriteAsync(Templates.Select(e => e.Source), operation).ConfigureAwait(true);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>
    /// templates.json へ書く。<b>書けたときだけ true</b>。読めなかったファイルは JsonFileStore が黙って
    /// 上書きを見送るため、先に確かめて「保存できていない」と伝える（黙って成功扱いにしない）。
    /// </summary>
    private async Task<bool> WriteAsync(IEnumerable<PromptTemplate> templates, string operation)
    {
        var all = templates.ToList();
        GraftIssue? issue = null;
        if (new JsonFileStore().IsWriteProtected(_templateStore.TemplatesFilePath))
        {
            issue = GraftResult<bool>.Fail(
                ErrorCode.E402, "templates.json を読み取れなかったため、上書き保存しませんでした。",
                path: _templateStore.TemplatesFilePath).Errors.FirstOrDefault();
        }
        else
        {
            try
            {
                var saved = await _templateStore.SaveAsync(all).ConfigureAwait(true);
                if (!saved.IsSuccess) issue = saved.Errors.FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issue = GraftResult<bool>.Fail(
                    ErrorCode.E402, ExceptionMessages.Describe(ex), path: _templateStore.TemplatesFilePath).Errors.FirstOrDefault();
            }
        }

        ErrorIssue = issue;
        if (issue is null) return true;

        StatusMessage = $"テンプレートの{operation}ができませんでした（{issue.Code}）。templates.json に書けなかったため、変更は保存されていません。";
        return false;
    }

    private void RaiseCommandStates()
    {
        DeleteCommand.RaiseCanExecuteChanged();
        DuplicateCommand.RaiseCanExecuteChanged();
        CopyCommand.RaiseCanExecuteChanged();
        SetAsProjectDefaultCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>テンプレート1件分の編集用ラッパー。名前の右に表示する推定トークン数を保持する。</summary>
public sealed class TemplateEntry : ObservableObject
{
    private string _name;
    private string _body;
    private int _estimatedTokens = NotEstimated;

    /// <summary>推定トークン数がまだ数えられていない（プロジェクト未選択・展開に失敗）ことを表す値。</summary>
    public const int NotEstimated = -1;

    public TemplateEntry(PromptTemplate source)
    {
        Source = source;
        _name = source.Name;
        _body = source.Body;
    }

    public PromptTemplate Source { get; private set; }

    public string Id => Source.Id;

    public bool IsBuiltIn => Source.IsBuiltIn;

    public bool IsContinuation => Source.IsContinuation;

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string Body
    {
        get => _body;
        set => SetProperty(ref _body, value);
    }

    /// <summary>まだ保存していない変更があるか。</summary>
    public bool IsDirty => _name != Source.Name || _body != Source.Body;

    private string? _problem;

    /// <summary>保存できなかった理由。編集欄の近くに出す。無ければ null。</summary>
    public string? Problem
    {
        get => _problem;
        set => SetProperty(ref _problem, value);
    }

    /// <summary>
    /// 保存できた内容を覚える。編集欄の値（<see cref="Name"/>・<see cref="Body"/>）には触れない。
    /// 書いている間に打ち足された分は <see cref="IsDirty"/> のまま残り、次の保存に乗る。
    /// </summary>
    public void MarkSaved(PromptTemplate saved)
    {
        Source = saved;
        Problem = null;
    }

    /// <summary>保存していない入力を捨てて、保存されている内容へ戻す。</summary>
    public void Revert() => UpdateSource(Source);

    public int EstimatedTokens
    {
        get => _estimatedTokens;
        set
        {
            if (SetProperty(ref _estimatedTokens, value)) OnPropertyChanged(nameof(EstimatedTokensText));
        }
    }

    /// <summary>一覧の右側に出す文字。数えられていないときは数字の代わりに「—」を出す。</summary>
    public string EstimatedTokensText => _estimatedTokens < 0 ? "—" : $"約{_estimatedTokens}トークン";

    public void UpdateSource(PromptTemplate updated)
    {
        Source = updated;
        _name = updated.Name;
        _body = updated.Body;
        Problem = null;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Body));
    }
}
