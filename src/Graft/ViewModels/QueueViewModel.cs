using System.Collections.ObjectModel;
using System.Windows.Input;
using Graft.Core;
using Graft.Features;
using Graft.Platform;

namespace Graft.ViewModels;

/// <summary>キューの項目を選んだときに出す差分の1行。</summary>
public sealed record QueueDiffLine(DiffLineKind Kind, string Text)
{
    /// <summary>色だけに頼らないための行頭の印。</summary>
    public string Marker => Kind switch
    {
        DiffLineKind.Added => "+",
        DiffLineKind.Removed => "-",
        _ => " ",
    };

    public bool IsAdded => Kind == DiffLineKind.Added;

    public bool IsRemoved => Kind == DiffLineKind.Removed;
}

/// <summary>
/// パッチキューの1ブロック行（仕様書4.10）。<see cref="QueueWindow"/> の一覧表示に使う。
/// </summary>
public sealed class QueuedBlockRowViewModel
{
    public QueuedBlockRowViewModel(QueuedBlock block)
    {
        Block = block ?? throw new ArgumentNullException(nameof(block));
        (CountText, DiffCaptionText, DiffLines) = Describe(block.Block);
    }

    /// <summary>
    /// 増減行数。同じファイルへの似た説明の項目が並ぶと、時刻だけでは見分けられないため出す。
    /// 行数を言えない操作（削除・移動など）では空。
    /// </summary>
    public string CountText { get; }

    public bool HasCountText => CountText.Length > 0;

    /// <summary>差分の見方の一文。</summary>
    public string DiffCaptionText { get; }

    /// <summary>
    /// このブロックの中身の差分。キューの項目はまだ解析していないので、今のファイルとは比べず、
    /// ブロックが持つ「探す内容」と「置き換える内容」だけを比べる。
    /// </summary>
    public IReadOnlyList<QueueDiffLine> DiffLines { get; }

    private const int DiffContextLines = 3;

    private static (string Count, string Caption, IReadOnlyList<QueueDiffLine> Lines) Describe(PatchBlock block)
    {
        switch (block)
        {
            case SearchReplaceBlock sr:
            {
                var lines = new List<QueueDiffLine>();
                var added = 0;
                var removed = 0;
                foreach (var pair in sr.Pairs)
                {
                    if (lines.Count > 0) lines.Add(new QueueDiffLine(DiffLineKind.Omitted, "（次の箇所）"));
                    var diff = DiffBuilder.Build(block.Path, pair.SearchText, pair.ReplaceText, DiffContextLines);
                    added += diff.Added;
                    removed += diff.Removed;
                    lines.AddRange(diff.Hunks.SelectMany(h => h.Lines).Select(l => new QueueDiffLine(l.Kind, l.Text)));
                }

                // 範囲指定（開始と終了だけを書く省略記法）は、消える行数がファイルを読まないと分からない。
                return sr.Pairs.Any(p => p.IsRange)
                    ? ("範囲指定の置き換え", "範囲の開始と終了だけが書かれているため、消える行は一部しか出ません。", lines)
                    : ($"+{added} -{removed} 行", "このブロックが置き換える内容です（今のファイルとは比べていません）。", lines);
            }

            case FullContentBlock full:
                return WholeText(full.Content, DiffLineKind.Unchanged, n => $"全 {n} 行", "ファイル全体を次の内容にします。");

            case AppendBlock append:
                return WholeText(append.Content, DiffLineKind.Added, n => $"+{n} 行", "ファイルの末尾に次の内容を足します。");

            case PrependBlock prepend:
                return WholeText(prepend.Content, DiffLineKind.Added, n => $"+{n} 行", "ファイルの先頭に次の内容を足します。");

            case RenameBlock rename:
                return (string.Empty, $"「{rename.FromPath}」を「{rename.ToPath}」へ移します。", Array.Empty<QueueDiffLine>());

            case DeleteBlock:
                return (string.Empty, "このファイルを削除します。", Array.Empty<QueueDiffLine>());

            default:
                return (string.Empty, "表示する行はありません。", Array.Empty<QueueDiffLine>());
        }
    }

    private static (string, string, IReadOnlyList<QueueDiffLine>) WholeText(
        string content, DiffLineKind kind, Func<int, string> count, string caption)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n')
            .Select(t => new QueueDiffLine(kind, t))
            .ToList();
        return (count(lines.Count), caption, lines);
    }

    /// <summary>元のキュー項目。</summary>
    public QueuedBlock Block { get; }

    public string PathText => Block.Block.Path;

    /// <summary>
    /// 変更の説明。ブロック見出しの説明が無いときは、SEARCH行の説明、無ければ操作の種類から補う。
    /// 以前はブロック見出しの説明だけを見ていたため、説明は SEARCH 行の「# …」に書かれるのが普通の
    /// SEARCH/REPLACE 形式では、ほぼ常に「（説明なし）」になっていた（接ぎ木パネルの一覧は
    /// 同じ補い方をしており、そちらでは出ていた）。
    /// </summary>
    public string DescriptionText
    {
        get
        {
            var block = Block.Block;
            if (!string.IsNullOrWhiteSpace(block.Description)) return block.Description!;

            if (block is Core.SearchReplaceBlock sr)
            {
                var first = sr.Pairs.Select(p => p.Description).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
                if (first is not null) return sr.Pairs.Count > 1 ? $"{first}（ほか{sr.Pairs.Count - 1}箇所）" : first;
                return sr.Pairs.Count > 1 ? $"{sr.Pairs.Count}箇所の変更" : "変更";
            }

            return block.Kind switch
            {
                Core.BlockKind.FullContent => "ファイル全体の書き換え",
                Core.BlockKind.Delete => "削除",
                Core.BlockKind.Rename => "移動・改名",
                Core.BlockKind.Mkdir => "フォルダ作成",
                Core.BlockKind.Append => "末尾へ追記",
                Core.BlockKind.Prepend => "先頭へ挿入",
                _ => "変更",
            };
        }
    }

    public string AddedAtText => Block.AddedAt.LocalDateTime.ToString("HH:mm:ss");

    /// <summary>色のみに依存しないための読み上げ用テキスト（8.14）。</summary>
    public string AutomationName => HasCountText
        ? $"{PathText}、{DescriptionText}、{CountText}、{AddedAtText}追加"
        : $"{PathText}、{DescriptionText}、{AddedAtText}追加";
}

/// <summary>
/// パッチキュー管理ウィンドウ（<see cref="QueueWindow"/>）のViewModel。仕様書4.10。
/// キュー内のブロックを一覧表示し、個別削除・全削除・結合適用（<see cref="MergeRequested"/>）を提供する。
/// 実際の結合・ドライラン・適用は <see cref="MainViewModel"/> 側（既存の適用フローを再利用）が行う。
/// </summary>
public sealed class QueueViewModel : ObservableObject
{
    private readonly PatchQueue _queue;
    private readonly IDialogService _dialogs;

    public QueueViewModel(PatchQueue queue, IDialogService dialogs)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));

        RemoveCommand = new RelayCommand<QueuedBlockRowViewModel>(RemoveItem);
        ClearCommand = new AsyncRelayCommand(ClearAsync, () => Items.Count > 0, context: "キューのクリア");
        MergeCommand = new RelayCommand(() => MergeRequested?.Invoke(this, EventArgs.Empty), () => Items.Count > 0);

        Refresh();
    }

    private QueuedBlockRowViewModel? _selected;

    /// <summary>差分を出している行。</summary>
    public QueuedBlockRowViewModel? SelectedItem
    {
        get => _selected;
        set => SetProperty(ref _selected, value, () => OnPropertyChanged(nameof(HasSelection)));
    }

    public bool HasSelection => _selected is not null;

    /// <summary>キュー内のブロック一覧。追加順。</summary>
    public ObservableCollection<QueuedBlockRowViewModel> Items { get; } = new();

    /// <summary>キューが空かどうか（空状態表示に使う、仕様書8.8）。</summary>
    public bool IsEmpty => Items.Count == 0;

    /// <summary>選択中の行を削除する。</summary>
    public ICommand RemoveCommand { get; }

    /// <summary>キュー全体を空にする。</summary>
    public ICommand ClearCommand { get; }

    /// <summary>キューを1つのパッチへ結合し、通常の解析・適用フローへ乗せることを要求する。</summary>
    public ICommand MergeCommand { get; }

    /// <summary>「結合して適用」が要求されたことの通知。MainViewModelが購読し実際の処理を行う。</summary>
    public event EventHandler? MergeRequested;

    /// <summary>PatchQueueの現在の内容を読み直して一覧へ反映する。</summary>
    public void Refresh()
    {
        var selectedId = _selected?.Block.Id;
        Items.Clear();
        foreach (var block in _queue.Items)
        {
            Items.Add(new QueuedBlockRowViewModel(block));
        }

        // 消した行を選んでいたときは先頭へ。一覧を開いた直後から、どれかの差分が見えるようにする。
        SelectedItem = Items.FirstOrDefault(i => i.Block.Id == selectedId) ?? Items.FirstOrDefault();
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void RemoveItem(QueuedBlockRowViewModel? row)
    {
        if (row is null) return;
        _queue.Remove(row.Block.Id);
        Refresh();
    }

    private async Task ClearAsync()
    {
        var confirmed = await _dialogs
            .ConfirmDestructiveAsync("キューを空にする", "パッチキューの内容をすべて削除します。よろしいですか？", "すべて削除")
            .ConfigureAwait(true);
        if (!confirmed) return;

        _queue.Clear();
        Refresh();
    }
}
