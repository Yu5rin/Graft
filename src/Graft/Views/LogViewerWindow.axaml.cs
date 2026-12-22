using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Graft.Platform;

namespace Graft.Views;

/// <summary>
/// 機能2（ログの参照手段）「最新のログを表示」の専用ウィンドウ。<see cref="ShortcutsWindow"/>と
/// 同じく静的表示が主体のためViewModelは持たず、表示内容はコンストラクタで受け取る。
/// クリップボードへの書き込みは、機能1の「詳細をコピー」と同じ既定経路
/// （<see cref="AvaloniaUiServices.SharedClipboard"/>。Linuxでは自前のX11実装を優先する）を再利用する。
/// </summary>
public partial class LogViewerWindow : Window
{
    private readonly string _tailText;

    /// <summary>デザイナ・XAMLローダー向けの既定コンストラクタ。実際の表示には<see cref="LogViewerWindow(string, string)"/>を使う。</summary>
    public LogViewerWindow() : this(string.Empty, string.Empty)
    {
    }

    public LogViewerWindow(string filePath, string tailText)
    {
        InitializeComponent();
        _tailText = tailText;
        FilePathText.Text = string.IsNullOrEmpty(filePath) ? string.Empty : filePath;
        LogContentText.Text = tailText;

        FindButton.Click += (_, _) => Finder.Open();
        Finder.QueryChanged += Search;
        Finder.StepRequested += Step;
        Finder.Closed += () =>
        {
            LogContentText.SelectionStart = LogContentText.SelectionEnd = LogContentText.CaretIndex;
            CloseButton.Focus();
        };

        AddHandler(KeyDownEvent, OnTunnelKeyDown, RoutingStrategies.Tunnel);
        // 細かいユーザビリティ改善5: ログ内容は読み取り専用の閲覧欄のため、初期フォーカスは既定ボタンへ。
        Loaded += (_, _) => CloseButton.Focus();
    }

    private void OnCopyClicked(object? sender, RoutedEventArgs e)
        => AvaloniaUiServices.SharedClipboard.SetText(_tailText);

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (Finder.HandleKey(e)) return;
        if (e.Key == Key.Escape) Close();
    }

    private readonly List<int> _hits = new();
    private int _hitIndex;

    private void Search()
    {
        _hits.Clear();
        _hitIndex = 0;
        var query = Finder.Query;
        var text = LogContentText.Text ?? string.Empty;
        if (query.Length > 0)
        {
            for (var i = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); i >= 0;
                 i = text.IndexOf(query, i + query.Length, StringComparison.OrdinalIgnoreCase))
            {
                _hits.Add(i);
            }
        }

        // ログは新しい行が下にある。調べるのはたいてい直近の出来事なので、最後の一致から見せる。
        _hitIndex = Math.Max(_hits.Count - 1, 0);
        ShowHit();
    }

    private void Step(int direction)
    {
        if (_hits.Count == 0) return;
        _hitIndex = (_hitIndex + direction + _hits.Count) % _hits.Count;
        ShowHit();
    }

    private void ShowHit()
    {
        Finder.ShowCount(_hits.Count == 0 ? 0 : _hitIndex + 1, _hits.Count);
        if (_hits.Count == 0) return;
        var start = _hits[_hitIndex];
        LogContentText.CaretIndex = start + Finder.Query.Length;
        LogContentText.SelectionStart = start;
        LogContentText.SelectionEnd = start + Finder.Query.Length;
    }
}
