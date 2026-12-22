using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Graft.Platform;

namespace Graft.Views;

/// <summary>
/// 取扱説明書機能: F1・ツールバーの「?」メニュー「取扱説明書」の専用ウィンドウ。
/// <see cref="ShortcutsWindow"/>・<see cref="LogViewerWindow"/>・<see cref="OpenSourceLicensesWindow"/>
/// と同じく静的表示が主体のためViewModelは持たない。
///
/// 【本文の持ち方】
/// <c>docs/取扱説明書.md</c> を埋め込みリソースとしてアセンブリへ同梱する（Graft.csproj参照）。
/// 発行設定（PublishSingleFile=true）では発行フォルダに含めるファイルを実行ファイル本体・
/// ネイティブDLL3つの計4ファイルへ絞り込んでおり（Graft.csprojのコメント参照）、
/// <c>docs/</c> フォルダそのものは配布物に含まれない。そのため、外部ファイルとして
/// 参照する経路（<see cref="IFileManagerLauncher"/>でOSの既定アプリから開く等）は
/// 配布後の実機で「ファイルが見つからない」事故になる。オープンソースライセンス表記
/// （<see cref="OpenSourceLicensesWindow"/>）と同じ理由・同じ方式で埋め込みリソース化した。
///
/// 【表示の装飾】
/// 利用者からの指摘対応: 埋め込んだMarkdownをそのままプレーンテキスト表示していたが、
/// 見出し・箇条書き・表などが視覚的に分かるよう装飾表示してほしいとの指摘を受けた。
/// <see cref="ManualMarkdownRenderer"/>（自前の軽量パーサ。外部ライブラリは追加しない方針）で
/// Avalonia標準コントロールへ組み立て、<see cref="ManualContentPanel"/>へ流し込む。
/// 目次（Markdown内の[見出し名](#アンカー)）はクリックで該当見出しへスクロールする
/// （<see cref="JumpToAnchor"/>）。
/// </summary>
public partial class ManualWindow : Window
{
    /// <summary>埋め込みリソース名。Graft.csprojのLogicalNameと一致させる。</summary>
    internal const string ResourceName = "Graft.Docs.取扱説明書.md";

    private readonly string _manualText;
    private readonly IReadOnlyDictionary<string, Control> _anchors;

    public ManualWindow()
    {
        InitializeComponent();
        _manualText = LoadManualText();

        var rendered = ManualMarkdownRenderer.Render(_manualText, JumpToAnchor);
        _anchors = rendered.Anchors;
        foreach (var block in rendered.Blocks)
        {
            ManualContentPanel.Children.Add(block.Control);
        }

        BackToTocButton.Click += (_, _) => JumpToAnchor(TocAnchor);
        FindButton.Click += (_, _) => Finder.Open();
        Finder.QueryChanged += Search;
        Finder.StepRequested += Step;
        Finder.Closed += () =>
        {
            ClearSelection();
            _hits.Clear();
            CloseButton.Focus();
        };

        AddHandler(KeyDownEvent, OnTunnelKeyDown, RoutingStrategies.Tunnel);
        // 細かいユーザビリティ改善5: 本文は読み取り専用の閲覧欄のため、初期フォーカスは既定ボタンへ。
        Loaded += (_, _) => CloseButton.Focus();
    }

    /// <summary>埋め込みリソースから取扱説明書の本文（生のMarkdown）を読み込む。読み込めない場合は利用者に分かる文言を返す。</summary>
    private static string LoadManualText()
    {
        try
        {
            using var stream = typeof(ManualWindow).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null) return "取扱説明書を読み込めませんでした。";

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return "取扱説明書を読み込めませんでした。";
        }
    }

    /// <summary>目次から該当見出しへスクロールする。未知のアンカーは何もしない（壊れたリンクで例外にしない）。</summary>
    private void JumpToAnchor(string anchor)
    {
        if (_anchors.TryGetValue(anchor, out var target))
        {
            target.BringIntoView();
        }
    }

    private void OnCopyClicked(object? sender, RoutedEventArgs e)
        => AvaloniaUiServices.SharedClipboard.SetText(_manualText);

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (Finder.HandleKey(e)) return;
        if (e.Key == Key.Escape) Close();
    }

    /// <summary>目次の見出し（「## 目次」）のアンカー名。</summary>
    internal const string TocAnchor = "目次";

    private readonly List<(SelectableTextBlock Block, int Start, int Length)> _hits = new();
    private int _hitIndex;

    private void Search()
    {
        ClearSelection();
        _hits.Clear();
        _hitIndex = 0;
        var query = Finder.Query;
        if (query.Length > 0)
        {
            // 本文はすべて SelectableTextBlock で組んである（ManualMarkdownRenderer）。木の順が文書の順になる。
            foreach (var block in ManualContentPanel.GetVisualDescendants().OfType<SelectableTextBlock>())
            {
                var text = LayoutText(block);
                for (var i = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); i >= 0;
                     i = text.IndexOf(query, i + query.Length, StringComparison.OrdinalIgnoreCase))
                {
                    _hits.Add((block, i, query.Length));
                }
            }
        }

        ShowHit();
    }

    private void Step(int direction)
    {
        if (_hits.Count == 0) return;
        ClearSelection();
        _hitIndex = (_hitIndex + direction + _hits.Count) % _hits.Count;
        ShowHit();
    }

    private void ShowHit()
    {
        Finder.ShowCount(_hits.Count == 0 ? 0 : _hitIndex + 1, _hits.Count);
        if (_hits.Count == 0) return;
        var (block, start, length) = _hits[_hitIndex];
        // 素の選択色は暗い画面でほとんど見えないため、一致はアクセント色を薄く敷いて示す（文字は読める濃さ）。
        if (this.TryFindResource("Accent", ActualThemeVariant, out var accent) && accent is ISolidColorBrush brush)
        {
            block.SelectionBrush = new SolidColorBrush(brush.Color, 0.45);
        }
        block.SelectionStart = start;
        block.SelectionEnd = start + length;
        // インラインコードは文字の下に自分の地色を塗るため、そのままだと選択の色が隠れる。一致に重なる分だけ、
        // 一時的に地色を外す（破棄すると元に戻る）。
        if (block.Inlines is { } inlines) RevealBackground(inlines, start, start + length, 0);
        // 長い段落やコードブロックでは、ブロックの先頭ではなく一致した行を見せる。上下に少し余白を持たせる。
        var at = block.TextLayout.HitTestTextPosition(start);
        block.BringIntoView(new Rect(at.X, at.Y - 48, Math.Max(at.Width, 1), at.Height + 96));
    }

    private void ClearSelection()
    {
        if (_hits.Count == 0) return;
        var block = _hits[_hitIndex].Block;
        block.SelectionStart = 0;
        block.SelectionEnd = 0;
        block.ClearValue(SelectableTextBlock.SelectionBrushProperty);
        foreach (var restore in _hiddenBackgrounds) restore.Dispose();
        _hiddenBackgrounds.Clear();
    }

    private readonly List<IDisposable> _hiddenBackgrounds = new();

    private int RevealBackground(InlineCollection inlines, int start, int end, int at)
    {
        foreach (var inline in inlines)
        {
            var from = at;
            at = inline switch
            {
                Run run => at + (run.Text?.Length ?? 0),
                Span span => RevealBackground(span.Inlines, start, end, at),
                LineBreak => at + Environment.NewLine.Length,
                InlineUIContainer => at + 1,
                _ => at,
            };
            if (inline is Run or Span && from < end && at > start && inline.Background is not null
                && inline.SetValue(TextElement.BackgroundProperty, null, BindingPriority.Animation) is { } restore)
            {
                _hiddenBackgrounds.Add(restore);
            }
        }

        return at;
    }

    /// <summary>
    /// 選択の位置の数え方（組版上の文字位置）に合わせた本文。埋め込みの部品（リンクのボタン）は 1 文字ぶんを
    /// 占めるため、置き換え文字を入れてずれないようにする。
    /// </summary>
    private static string LayoutText(SelectableTextBlock block)
    {
        if (block.Inlines is not { Count: > 0 } inlines) return block.Text ?? string.Empty;
        var sb = new StringBuilder();
        Append(sb, inlines);
        return sb.ToString();

        static void Append(StringBuilder sb, InlineCollection inlines)
        {
            foreach (var inline in inlines)
            {
                switch (inline)
                {
                    case Run run: sb.Append(run.Text); break;
                    case Span span: Append(sb, span.Inlines); break;
                    case LineBreak: sb.Append(Environment.NewLine); break;
                    case InlineUIContainer: sb.Append('\uFFFC'); break;
                }
            }
        }
    }
}
