using System.Collections.ObjectModel;
using Graft.Core;
using Graft.Core.PromptFocus;
using Graft.Features;
using Graft.Infra;
using Graft.Platform;

namespace Graft.ViewModels;

/// <summary>
/// 設定の「依頼の観点」タブ（仕様書_ブックの情報と依頼の観点 6.6）。<see cref="PromptTemplateViewModel"/> と同じ作りで、
/// 一覧・追加・削除・保存を持ち、テンプレートの画面にはない「複製」を足している。
///
/// 【組み込みは編集も削除もできない】組み込みの観点（<see cref="PromptFocus.IsBuiltIn"/>）は、
/// 版を上げたときにコード側の最新の文へ差し替わる前提で <c>focus.json</c> に書かない。
/// 手を加えたいときは「複製」で自作の観点（<c>custom-&lt;Guid&gt;</c>）に写してから編集する。
/// 自作の観点の編集は自動で保存する（<see cref="CommitAsync"/>。欄を離れた・別の観点へ移った・画面を閉じる）。
/// 保存できない内容（名前が空など）は書かずに、理由を <see cref="FocusEntry.Problem"/> に出して入力を残す。
/// </summary>
public sealed class PromptFocusSettingsViewModel : ObservableObject
{
    private readonly PromptFocusStore _store;
    private readonly IDialogService _dialogService;

    private FocusEntry? _selectedFocus;
    private string? _statusMessage;
    private GraftIssue? _errorIssue;

    // focus.json への書き込みを1本に並べる（PromptTemplateViewModel の同名のゲートと同じ理由）。
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public PromptFocusSettingsViewModel(AppPaths appPaths, IDialogService dialogService)
    {
        ArgumentNullException.ThrowIfNull(appPaths);
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _store = new PromptFocusStore(appPaths);

        Focuses = new ObservableCollection<FocusEntry>();
        AddCommand = new AsyncRelayCommand(AddAsync, context: "依頼の観点の追加");
        DuplicateCommand = new AsyncRelayCommand(DuplicateAsync, () => _selectedFocus is not null, context: "依頼の観点の複製");
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => _selectedFocus is { IsBuiltIn: false }, context: "依頼の観点の削除");
    }

    /// <summary>観点の一覧（組み込み17件＋自作。自作は追加順で組み込みの後ろ）。</summary>
    public ObservableCollection<FocusEntry> Focuses { get; }

    /// <summary>見出しの選択肢（<see cref="PromptFocusGroups.All"/>）。</summary>
    public IReadOnlyList<string> GroupChoices => PromptFocusGroups.All;

    public AsyncRelayCommand AddCommand { get; }
    public AsyncRelayCommand DuplicateCommand { get; }
    public AsyncRelayCommand DeleteCommand { get; }

    public FocusEntry? SelectedFocus
    {
        get => _selectedFocus;
        set
        {
            var previous = _selectedFocus;
            if (!SetProperty(ref _selectedFocus, value, RaiseCommandStates)) return;
            LeaveEntry(previous);
        }
    }

    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    /// <summary>読み込み・保存失敗時のエラー（コード＋対処方法）。</summary>
    public GraftIssue? ErrorIssue
    {
        get => _errorIssue;
        private set => SetProperty(ref _errorIssue, value);
    }

    /// <summary>設定画面の表示時に一度呼ぶ。観点の一覧を読み込む。</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        // 読めなくても、設定画面全体の初期化を止めない（組み込みの観点だけは必ず出す）。
        GraftResult<IReadOnlyList<PromptFocus>> loaded;
        try
        {
            loaded = await _store.LoadAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SafeHandler.OnUnexpected?.Invoke("依頼の観点の読み込み", ex);
            loaded = GraftResult<IReadOnlyList<PromptFocus>>.Ok(PromptFocusStore.BuiltIns);
        }

        ErrorIssue = loaded.Errors.FirstOrDefault();
        // 開き直しは保存されている内容から始め直す（破棄した入力を自動保存に乗せない）。
        _selectedFocus = null;
        OnPropertyChanged(nameof(SelectedFocus));
        Focuses.Clear();
        foreach (var focus in loaded.Value) Focuses.Add(Watch(new FocusEntry(focus)));
        SelectedFocus = Focuses.FirstOrDefault();
    }

    private async Task AddAsync()
    {
        var name = await _dialogService.PromptAsync("依頼の観点の追加", "観点の名前を入力してください。").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name)) return;

        name = name.Trim();
        var focus = new PromptFocus
        {
            Id = NewCustomId(),
            Group = PromptFocusGroups.Mine,
            Name = name,
            Body = PromptFocusStore.EnsureHeading(name, string.Empty),
        };
        var entry = Watch(new FocusEntry(focus));
        Focuses.Add(entry);
        if (!await PersistCustomAsync("追加").ConfigureAwait(true))
        {
            // 書けなかった観点を一覧に残すと、「追加された」ように見えて、設定を閉じると消える。
            Focuses.Remove(entry);
            return;
        }

        SelectedFocus = entry;
        StatusMessage = "観点を追加しました。指示文を書くと、欄を離れたときに自動で保存します。";
    }

    /// <summary>
    /// 選んでいる観点（組み込みでも自作でも）を、自作の観点として写す。写したものは「（複製）」を名前に足し、
    /// 見出し・ツールチップ・指示文・VBA追記・VBA専用をそのまま引き継ぐ。組み込みの指示文を土台に
    /// 自分の言い回しへ直したいときの入口（テンプレートの画面にはない操作）。
    /// </summary>
    private async Task DuplicateAsync()
    {
        if (_selectedFocus is null) return;
        var source = _selectedFocus;
        var name = source.Name + "（複製）";
        var focus = new PromptFocus
        {
            Id = NewCustomId(),
            Group = source.Group,
            Name = name,
            Tooltip = source.Tooltip,
            Body = source.Body,
            VbaAddendum = string.IsNullOrWhiteSpace(source.VbaAddendum) ? null : source.VbaAddendum,
            VbaOnly = source.VbaOnly,
            IsBuiltIn = false,
        };
        var entry = Watch(new FocusEntry(focus));
        Focuses.Add(entry);
        if (!await PersistCustomAsync("複製").ConfigureAwait(true))
        {
            Focuses.Remove(entry);
            return;
        }

        SelectedFocus = entry;
        StatusMessage = $"「{source.Name}」を複製しました。";
    }

    private async Task DeleteAsync()
    {
        if (_selectedFocus is not { IsBuiltIn: false } entry) return;
        var confirmed = await _dialogService
            .ConfirmAsync("依頼の観点の削除", $"観点「{entry.Name}」を削除します。よろしいですか？", "削除する")
            .ConfigureAwait(true);
        if (!confirmed) return;

        var index = Focuses.IndexOf(entry);
        Focuses.Remove(entry);
        if (!await PersistCustomAsync("削除").ConfigureAwait(true))
        {
            // 消せていないので、一覧に戻す。
            Focuses.Insert(Math.Min(index, Focuses.Count), entry);
            SelectedFocus = entry;
            return;
        }

        SelectedFocus = Focuses.FirstOrDefault();
        StatusMessage = "観点を削除しました。";
    }

    /// <summary>
    /// 自作の観点1件の打ちかけを保存する（欄を離れた・別の観点へ移った・画面を閉じる）。
    /// 保存できたか、保存するものが無ければ true。編集欄の文字は書き換えない
    /// （指示文へ見出しを補うので、書き換えるとカーソル位置が飛ぶ。補った結果は、別の観点へ移って
    /// 戻ったときに見える）。
    /// </summary>
    public async Task<bool> CommitAsync(FocusEntry? entry)
    {
        if (entry is not { IsBuiltIn: false }) return true;

        await _saveGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (!Focuses.Contains(entry) || !entry.IsDirty) return true;

            var problem = Validate(entry);
            if (problem is not null)
            {
                entry.Problem = problem;
                StatusMessage = problem;
                return false;
            }

            var name = entry.Name.Trim();
            var raw = entry.Snapshot();
            var updated = entry.Source with
            {
                Name = name,
                Group = raw.Group,
                Tooltip = raw.Tooltip.Trim(),
                // 先頭が「## 」でなければ「## 名前」の行を補う。依頼文の中で観点ごとの見出しがそろうようにするため。
                Body = PromptFocusStore.EnsureHeading(name, raw.Body),
                VbaAddendum = string.IsNullOrWhiteSpace(raw.VbaAddendum) ? null : raw.VbaAddendum.TrimEnd(),
                VbaOnly = raw.VbaOnly,
            };
            if (!await WriteAsync(Focuses.Select(e => ReferenceEquals(e, entry) ? updated : e.Source), "保存").ConfigureAwait(true))
            {
                entry.Problem = StatusMessage;
                return false;
            }

            entry.MarkSaved(updated, raw);
            StatusMessage = "観点を保存しました。";
            return true;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>画面を閉じる前に、打ちかけをすべて保存する。保存できずに残った観点を返す。</summary>
    public async Task<IReadOnlyList<FocusEntry>> FlushAsync()
    {
        foreach (var entry in Focuses.Where(e => !e.IsBuiltIn).ToList())
        {
            await CommitAsync(entry).ConfigureAwait(true);
        }
        return Focuses.Where(e => e.IsDirty).ToList();
    }

    private static string? Validate(FocusEntry entry)
    {
        if (entry.Name.Trim().Length == 0) return "観点の名前を入力してください。名前が空の間は保存しません。";

        // 「VBA」の見出しを選べるのは、VBA専用の観点だけ（仕様書6.6）。VBAでないプロジェクトにも出る観点が
        // 「VBA」の見出しに並ぶと、見出しの意味（VBA プロジェクトのときだけ出す）と食い違うため。
        if (entry.Group == PromptFocusGroups.Vba && !entry.VbaOnly)
        {
            return "見出し「VBA」は、VBA 専用の観点でだけ選べます。「VBA プロジェクトのときだけ出す」にチェックを入れてください。";
        }

        return null;
    }

    private void LeaveEntry(FocusEntry? previous)
    {
        if (previous is null) return;
        _ = SafeHandler.RunAsync("依頼の観点の保存", async () =>
        {
            // 離れた観点はもう画面に出ていないので、整えた値（補った見出しなど）を欄へ戻してよい。
            if (await CommitAsync(previous).ConfigureAwait(true) && !previous.IsDirty) previous.Revert();
        });
    }

    private FocusEntry Watch(FocusEntry entry)
    {
        entry.PropertyChanged += (sender, e) =>
        {
            if (e.PropertyName is not (nameof(FocusEntry.Name) or nameof(FocusEntry.Group) or nameof(FocusEntry.VbaOnly))) return;

            // 理由を出している間は、直ったらその場で消す。
            if (entry.Problem is not null) entry.Problem = Validate(entry);

            // 選択欄とチェックは、他のタブと同じく選んだ瞬間に保存する（文字の欄は欄を離れたとき）。
            if (e.PropertyName != nameof(FocusEntry.Name) && ReferenceEquals(entry, _selectedFocus) && entry.IsDirty)
            {
                _ = SafeHandler.RunAsync("依頼の観点の保存", () => CommitAsync(entry));
            }
        };
        return entry;
    }

    /// <summary>
    /// 自作の観点を focus.json へ保存する。<b>書けたときだけ true</b>。書けなかったとき（他のアプリが掴んでいて E402 で
    /// 保護中・ディスクの問題など）は、失敗を <see cref="StatusMessage"/> と <see cref="ErrorIssue"/> で伝える。
    /// 結果を見ないと、書かれていないのに「追加しました」と出てしまう（呼び出し側は、成功の文言を出す前にこの結果を見る）。
    /// </summary>
    private async Task<bool> PersistCustomAsync(string operation)
    {
        await _saveGate.WaitAsync().ConfigureAwait(true);
        try
        {
            return await WriteAsync(Focuses.Select(e => e.Source), operation).ConfigureAwait(true);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task<bool> WriteAsync(IEnumerable<PromptFocus> focuses, string operation)
    {
        var saved = await _store.SaveAsync(focuses.ToList()).ConfigureAwait(true);
        if (saved.IsSuccess)
        {
            ErrorIssue = null;
            return true;
        }

        ErrorIssue = saved.Errors.FirstOrDefault();
        StatusMessage = $"観点の{operation}ができませんでした（{ErrorIssue?.Code}）。focus.json に書けなかったため、変更は保存されていません。";
        return false;
    }

    private static string NewCustomId() => $"custom-{Guid.NewGuid():N}";

    private void RaiseCommandStates()
    {
        DuplicateCommand.RaiseCanExecuteChanged();
        DeleteCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>観点1件分の編集用ラッパー。保存できるまで <see cref="Source"/>（保存されている値）は変わらない。</summary>
public sealed class FocusEntry : ObservableObject
{
    private string _name;
    private string _group;
    private string _tooltip;
    private string _body;
    private string _vbaAddendum;
    private bool _vbaOnly;
    private string? _problem;

    // 最後に読み込んだ・保存したときの、編集欄の値。これと違えば「打ちかけ」。
    // Source と比べないのは、保存時に値を整える（前後の空白・見出しの補い）ためと、手で書いた
    // focus.json を、開いて閉じただけで書き換えたり確認を出したりしないため。
    private FocusFields _baseline;

    public FocusEntry(PromptFocus source)
    {
        Source = source;
        _name = source.Name;
        _group = source.Group;
        _tooltip = source.Tooltip;
        _body = source.Body;
        _vbaAddendum = source.VbaAddendum ?? string.Empty;
        _vbaOnly = source.VbaOnly;
        _baseline = Snapshot();
    }

    /// <summary>編集欄の今の値。</summary>
    public FocusFields Snapshot() => new(_name, _group, _tooltip, _body, _vbaAddendum, _vbaOnly);

    /// <summary>まだ保存していない変更があるか。</summary>
    public bool IsDirty => Snapshot() != _baseline;

    /// <summary>保存できない理由。編集欄の近くに出す。無ければ null。</summary>
    public string? Problem { get => _problem; set => SetProperty(ref _problem, value); }

    public PromptFocus Source { get; private set; }

    public string Id => Source.Id;

    public bool IsBuiltIn => Source.IsBuiltIn;

    /// <summary>編集できるか（組み込み以外）。編集欄の読み取り専用の切り替えに使う。</summary>
    public bool IsEditable => !Source.IsBuiltIn;

    public string Name { get => _name; set => SetProperty(ref _name, value); }

    // ComboBox は編集欄の対象が切り替わる途中で「未選択」を書き戻すことがある。見出しの無い観点は
    // 作れないので、空は受け付けない（受け付けると、触っていないのに打ちかけ扱いになる）。
    public string Group
    {
        get => _group;
        set
        {
            if (!string.IsNullOrEmpty(value)) SetProperty(ref _group, value);
        }
    }

    public string Tooltip { get => _tooltip; set => SetProperty(ref _tooltip, value); }

    public string Body
    {
        get => _body;
        set => SetProperty(ref _body, value, () => OnPropertyChanged(nameof(HasVariableWarning)));
    }

    public string VbaAddendum
    {
        get => _vbaAddendum;
        set => SetProperty(ref _vbaAddendum, value, () => OnPropertyChanged(nameof(HasVariableWarning)));
    }

    public bool VbaOnly { get => _vbaOnly; set => SetProperty(ref _vbaOnly, value); }

    /// <summary>
    /// 指示文に <c>{{</c> が含まれているか。観点の文では変数（<c>{{files}}</c> など）は展開されないので、
    /// 書いても意図どおりにならないことを編集欄の近くで知らせる（仕様書6.6。展開しない理由は
    /// <c>PromptTemplateRenderer</c> の再展開の防止）。
    /// </summary>
    public bool HasVariableWarning
        => _body.Contains("{{", StringComparison.Ordinal) || _vbaAddendum.Contains("{{", StringComparison.Ordinal);

    /// <summary>一覧の右に添える見出し名（「自分用」など）。</summary>
    public string GroupLabel => Source.IsBuiltIn ? $"{Source.Group}・組み込み" : Source.Group;

    /// <summary>
    /// 保存できた内容を覚える。編集欄の値には触れない（打っている最中にカーソルが飛ばないように）。
    /// </summary>
    public void MarkSaved(PromptFocus saved, FocusFields written)
    {
        Source = saved;
        _baseline = written;
        Problem = null;
        OnPropertyChanged(nameof(GroupLabel));
    }

    /// <summary>保存していない入力を捨てて、保存されている内容へ戻す。</summary>
    public void Revert() => UpdateSource(Source);

    public void UpdateSource(PromptFocus updated)
    {
        Source = updated;
        _name = updated.Name;
        _group = updated.Group;
        _tooltip = updated.Tooltip;
        _body = updated.Body;
        _vbaAddendum = updated.VbaAddendum ?? string.Empty;
        _vbaOnly = updated.VbaOnly;
        _baseline = Snapshot();
        Problem = null;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Group));
        OnPropertyChanged(nameof(Tooltip));
        OnPropertyChanged(nameof(Body));
        OnPropertyChanged(nameof(VbaAddendum));
        OnPropertyChanged(nameof(VbaOnly));
        OnPropertyChanged(nameof(GroupLabel));
        OnPropertyChanged(nameof(HasVariableWarning));
    }
}

/// <summary>観点の編集欄の値ひとまとまり。打ちかけの判定に使う。</summary>
public sealed record FocusFields(string Name, string Group, string Tooltip, string Body, string VbaAddendum, bool VbaOnly);
