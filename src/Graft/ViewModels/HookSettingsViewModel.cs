using System.Collections.ObjectModel;
using System.IO;
using Graft.Core;
using Graft.Features;
using Graft.Infra;
using Graft.Platform;

namespace Graft.ViewModels;

/// <summary>
/// 仕様書6.5・3.1の適用後フック管理を担う。設定画面の「適用後フック」タブが使う。
/// プロジェクトごとにフック（名前・コマンド・失敗時挙動）を追加・編集・削除し、
/// projects.json へ保存する（<see cref="ProjectStore"/> の既存の保存経路を使う）。
///
/// 【ここだけは自動保存しない】 ここに書いた文字列は実際に実行されるコマンドなので、打ちかけを勝手に
/// 保存すると、書きかけの命令が次の適用で走りうる。保存は「保存」ボタンか、対象の切り替え・画面を
/// 閉じるときの確認で利用者が「保存する」を選んだときだけにする。
/// </summary>
public sealed class HookSettingsViewModel : ObservableObject
{
    private readonly ProjectStore _projectStore;
    private readonly IDialogService _dialogService;

    private Project? _selectedProject;
    private HookEntry? _selectedHook;
    private string? _statusMessage;
    private bool _switching;

    public HookSettingsViewModel(ProjectStore projectStore, IDialogService dialogService)
    {
        _projectStore = projectStore ?? throw new ArgumentNullException(nameof(projectStore));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));

        Projects = new ObservableCollection<Project>();
        Hooks = new ObservableCollection<HookEntry>();
        Hooks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasUnsavedChanges));

        AddCommand = new AsyncRelayCommand(AddAsync, () => _selectedProject is not null, context: "コマンドの追加");
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => _selectedHook is not null, context: "コマンドの削除");
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => _selectedProject is not null, context: "コマンドの保存");
    }

    public ObservableCollection<Project> Projects { get; }

    public ObservableCollection<HookEntry> Hooks { get; }

    public AsyncRelayCommand AddCommand { get; }
    public AsyncRelayCommand DeleteCommand { get; }
    public AsyncRelayCommand SaveCommand { get; }

    /// <summary>失敗時挙動の選択肢。内部値は<see cref="HookFailureAction"/>の定数、表示のみ日本語。</summary>
    public IReadOnlyList<HookFailureOption> OnFailureOptions { get; } = new[]
    {
        new HookFailureOption("記録のみ", HookFailureAction.Ignore),
        new HookFailureOption("警告表示", HookFailureAction.Warn),
        new HookFailureOption("適用の取り消しを確認する", HookFailureAction.OfferRollback),
        new HookFailureOption("自動で適用を取り消す", HookFailureAction.AutoRollback),
    };

    /// <summary>保存値 → 表示名（<see cref="OnFailureOptions"/>と同じ内容。一覧の表示用）。</summary>
    internal static readonly IReadOnlyDictionary<string, string> FailureLabels = new Dictionary<string, string>
    {
        [HookFailureAction.Ignore] = "記録のみ",
        [HookFailureAction.Warn] = "警告表示",
        [HookFailureAction.OfferRollback] = "適用の取り消しを確認する",
        [HookFailureAction.AutoRollback] = "自動で適用を取り消す",
    };

    public Project? SelectedProject
    {
        get => _selectedProject;
        set
        {
            // 確認を出している間や一覧の差し替え中に、ComboBox が書き戻してくる値は受け付けない。
            if (_switching || ReferenceEquals(_selectedProject, value)) return;
            if (HasUnsavedChanges)
            {
                _switching = true;
                _ = SafeHandler.RunAsync("コマンドの対象の切り替え", () => ConfirmSwitchAsync(value));
                return;
            }
            SetProperty(ref _selectedProject, value, OnSelectedProjectChanged);
        }
    }

    /// <summary>保存していない追加・編集があるか。画面の注意書きと、閉じる・切り替えの確認に使う。</summary>
    public bool HasUnsavedChanges
        => _selectedProject is not null
            && !Hooks.Select(h => h.ToSource()).SequenceEqual(_selectedProject.PostApplyHooks);

    /// <summary>保存していない変更があるまま、別のプロジェクトへ切り替えようとしたときの3択。</summary>
    private async Task ConfirmSwitchAsync(Project? next)
    {
        try
        {
            // ComboBox は先に新しい項目を表示しているので、答えが出るまで元の表示へ戻す。
            // 値を受け取っている最中の通知は無視されるため、一拍おいてから知らせる。
            // また、バインディングは前回読んだ値と同じ通知を画面へ流さないので、
            // いったん新しい値を読ませてから戻す（一覧の中身は変えない）。
            await Task.Yield();
            var current = _selectedProject;
            _selectedProject = next;
            OnPropertyChanged(nameof(SelectedProject));
            _selectedProject = current;
            OnPropertyChanged(nameof(SelectedProject));

            var choice = await _dialogService.ConfirmThreeWayAsync(
                "適用後に実行するコマンド",
                $"「{_selectedProject?.DisplayName}」のコマンドに、保存していない変更があります。保存しますか？",
                "保存する", "破棄する").ConfigureAwait(true);
            if (choice is null) return;
            if (choice == true && !await TrySaveAsync().ConfigureAwait(true)) return;

            _selectedProject = next;
            OnPropertyChanged(nameof(SelectedProject));
            OnSelectedProjectChanged();
        }
        finally
        {
            _switching = false;
        }
    }

    /// <summary>保存していない変更を捨てて、保存されている一覧へ戻す。</summary>
    public void DiscardChanges()
    {
        OnSelectedProjectChanged();
        StatusMessage = null;
    }

    public HookEntry? SelectedHook
    {
        get => _selectedHook;
        set => SetProperty(ref _selectedHook, value, RaiseCommandStates);
    }

    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    /// <summary>プロジェクト一覧を読み込む。設定画面表示時に一度呼び出す。</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var loaded = await _projectStore.LoadAsync(ct).ConfigureAwait(true);
        // 開き直しは保存されている内容から始め直す。先に選択を外すのは、一覧を消すときの
        // ComboBox の書き戻しで「保存していない変更」の確認が出ないようにするため。
        _selectedProject = null;
        StatusMessage = null;
        OnSelectedProjectChanged();
        Projects.Clear();
        foreach (var project in ProjectStore.Sort(loaded.Value))
        {
            Projects.Add(project);
        }

        SelectedProject = Projects.FirstOrDefault();
    }

    private void OnSelectedProjectChanged()
    {
        Hooks.Clear();
        if (_selectedProject is not null)
        {
            foreach (var hook in _selectedProject.PostApplyHooks)
            {
                Hooks.Add(Watch(new HookEntry(hook)));
            }
        }
        SelectedHook = Hooks.FirstOrDefault();
        RaiseCommandStates();
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private HookEntry Watch(HookEntry entry)
    {
        entry.PropertyChanged += (_, _) => OnPropertyChanged(nameof(HasUnsavedChanges));
        return entry;
    }

    private Task AddAsync()
    {
        if (_selectedProject is null) return Task.CompletedTask;

        var entry = new HookEntry(new PostApplyHook { Name = "新しいコマンド", Command = string.Empty, OnFailure = HookFailureAction.Warn })
        {
            Saved = null,
        };
        Hooks.Add(Watch(entry));
        SelectedHook = entry;
        StatusMessage = "コマンドを追加しました。「保存」を押すと確定します。";
        return Task.CompletedTask;
    }

    private async Task DeleteAsync()
    {
        if (_selectedHook is not { } entry) return;
        var confirmed = await _dialogService
            .ConfirmAsync("コマンドの削除", $"コマンド「{entry.Name}」を削除します。よろしいですか？", "削除する")
            .ConfigureAwait(true);
        if (!confirmed) return;

        Hooks.Remove(entry);
        SelectedHook = Hooks.FirstOrDefault();

        // まだ保存していない行を消すだけなら、書くものは無い。
        if (entry.Saved is null) return;

        // 削除は確認済みなのですぐ保存する。ただし書くのは「保存されている内容から、この1件を除いたもの」。
        // 画面の値を丸ごと書くと、他の行の打ちかけのコマンドまで保存してしまう。
        var remaining = Hooks.Where(h => h.Saved is not null).Select(h => h.Saved!).ToList();
        await PersistAsync(remaining).ConfigureAwait(true);
    }

    private async Task SaveAsync() => await TrySaveAsync().ConfigureAwait(true);

    /// <summary>選択中プロジェクトのフック一覧をprojects.jsonへ保存する。保存できたら true。</summary>
    public async Task<bool> TrySaveAsync()
    {
        if (_selectedProject is null) return true;

        var entries = Hooks.ToList();
        var hooks = entries.Select(h => h.ToSource()).ToList();
        if (!await PersistAsync(hooks).ConfigureAwait(true)) return false;

        for (var i = 0; i < entries.Count; i++) entries[i].Saved = hooks[i];
        OnPropertyChanged(nameof(HasUnsavedChanges));
        return true;
    }

    private async Task<bool> PersistAsync(IReadOnlyList<PostApplyHook> hooks)
    {
        if (_selectedProject is null) return false;

        // 「LoadAsync → 該当行を差し替え → SaveAsync」の分離した形だと、読み込みから保存までの間に
        // 割り込んだ別の操作（適用によるNextRevisionの更新など）をリスト丸ごとの書き戻しで
        // 巻き戻しうる（ContextCollectViewModel.PersistFileStatesAsyncで実機に出た不具合と同じ形）。
        // 変えたいのはPostApplyHooksだけなので、ProjectStore.UpdateAsync（ゲートの中で読み込みから
        // 保存までを不可分に行う）でそのフィールドだけを最新の値に適用する。
        GraftResult<Project> updated;
        try
        {
            updated = await _projectStore
                .UpdateAsync(_selectedProject.Id, p => p with { PostApplyHooks = hooks })
                .ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = "コマンドを保存できませんでした。" + ExceptionMessages.Describe(ex);
            return false;
        }

        if (!updated.IsSuccess)
        {
            StatusMessage = "コマンドを保存できませんでした。" + updated.Errors.FirstOrDefault()?.ToDisplayText();
            return false;
        }

        _selectedProject = updated.Value;
        var selectedIndex = Projects.ToList().FindIndex(p => p.Id == _selectedProject.Id);
        // 一覧の項目を差し替えると ComboBox が選択を外そうとするので、その間の書き戻しは受け付けない。
        _switching = true;
        try
        {
            if (selectedIndex >= 0) Projects[selectedIndex] = _selectedProject;
        }
        finally
        {
            _switching = false;
        }
        OnPropertyChanged(nameof(SelectedProject));
        OnPropertyChanged(nameof(HasUnsavedChanges));

        StatusMessage = $"「{_selectedProject.DisplayName}」の適用後に実行するコマンドを保存しました。";
        return true;
    }

    private void RaiseCommandStates()
    {
        AddCommand.RaiseCanExecuteChanged();
        DeleteCommand.RaiseCanExecuteChanged();
        SaveCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>失敗時挙動の選択肢1件（表示ラベルと<see cref="HookFailureAction"/>の値の組）。</summary>
public sealed record HookFailureOption(string Label, string Value);

/// <summary>フック1件分の編集用ラッパー。</summary>
public sealed class HookEntry : ObservableObject
{
    private string _name;
    private string _command;
    private string _onFailure;

    public HookEntry(PostApplyHook source)
    {
        _name = source.Name;
        _command = source.Command;
        _onFailure = source.OnFailure;
        Saved = source;
    }

    /// <summary>この行が保存されている内容。追加しただけでまだ保存していなければ null。</summary>
    public PostApplyHook? Saved { get; set; }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string Command
    {
        get => _command;
        set => SetProperty(ref _command, value);
    }

    public string OnFailure
    {
        get => _onFailure;
        set
        {
            if (SetProperty(ref _onFailure, value)) OnPropertyChanged(nameof(OnFailureLabel));
        }
    }

    /// <summary>
    /// 一覧の右側に出す、失敗したときの扱いの表示名。保存値（<c>offerRollback</c> など内部の文字列）を
    /// そのまま見せると何のことか分からないため、選択肢（<see cref="HookSettingsViewModel.OnFailureOptions"/>）と
    /// 同じ日本語名を引く。未知の値（手で書き換えた settings 等）は値のまま出す。
    /// </summary>
    public string OnFailureLabel => HookSettingsViewModel.FailureLabels.TryGetValue(_onFailure, out var label) ? label : _onFailure;

    public PostApplyHook ToSource() => new() { Name = _name, Command = _command, OnFailure = _onFailure };
}
