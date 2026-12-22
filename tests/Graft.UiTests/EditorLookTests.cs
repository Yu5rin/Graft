using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using FluentAssertions;
using Graft.Features;
using Graft.Infra;
using Graft.Platform;
using Graft.Platform.Null;
using Graft.Themes;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;

namespace Graft.UiTests;

/// <summary>
/// エディタの色（選択・現在行・検索の一致）、案内文字と行番号の読みやすさ、全文検索の結果、
/// 色の変更、クイックオープンとコマンドパレットの表示を守る。
/// </summary>
public class EditorLookTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "graft-editor-look", Guid.NewGuid().ToString("N"));
    private readonly ShownWindowTracker _windows = new();

    public EditorLookTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        ThemeManager.SetTheme(AppTheme.Dark);
        _windows.Dispose();
        TempDirectoryCleanup.TryDeleteRecursive(_root);
        GC.SuppressFinalize(this);
    }

    private static Color Resource(string key)
    {
        Application.Current!.TryFindResource(key, null, out var value).Should().BeTrue($"{key} が必要");
        return (Color)value!;
    }

    // WCAG 2.x の相対輝度とコントラスト比。
    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
        var (hi, lo) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (hi + 0.05) / (lo + 0.05);
    }

    [AvaloniaFact(DisplayName = "選択・一致の上の本文、案内文字と行番号、枠線、折りたたみ印の対比が全テーマで足りる")]
    public void 全テーマの対比()
    {
        var failures = new List<string>();
        foreach (var theme in Enum.GetValues<AppTheme>().Where(t => t != AppTheme.System))
        {
            ThemeManager.SetTheme(theme);
            void Require(string fg, string bg, double min)
            {
                var ratio = Contrast(Resource(fg + "Color"), Resource(bg + "Color"));
                if (ratio < min) failures.Add($"{theme}: {fg} / {bg} = {ratio:F2}（{min} 以上）");
            }

            foreach (var fill in new[] { "EditorSelection", "EditorCurrentLine", "SearchMatch", "SearchCurrentMatch" })
            {
                Require("TextPrimary", fill, 4.5);
            }
            foreach (var bg in new[] { "BgBase", "BgSurface", "BgElevated" }) Require("TextPlaceholder", bg, 4.5);
            Require("SearchMatchBorder", "BgBase", 3.0);
            Require("SearchCurrentMatchBorder", "BgBase", 3.0);
            Require("SearchCurrentMatchBorder", "EditorSelection", 3.0);
            Require("FoldingMarker", "BgBase", 3.0);
            Require("FoldingMarker", "BgElevated", 3.0);
            // 塗りは淡いままにする（濃くすると色分けの文字が沈む）。
            var strength = Contrast(Resource("SearchMatchColor"), Resource("BgBaseColor"));
            if (strength > 1.4) failures.Add($"{theme}: 一致の塗りが濃い {strength:F2}");
        }

        failures.Should().BeEmpty();
    }

    [AvaloniaFact(DisplayName = "エディタの選択と現在行はテーマの色を使い、テーマの切り替えに追従する")]
    public async Task 選択と現在行はテーマの色()
    {
        var (_, pane) = await OpenEditorAsync("a.txt", "abc\ndef\n").ConfigureAwait(true);
        var editor = pane.GetControl<TextEditor>("Editor");

        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            ThemeManager.SetTheme(theme);
            Dispatcher.UIThread.RunJobs();
            ((ISolidColorBrush)editor.TextArea.SelectionBrush!).Color.Should().Be(Resource("EditorSelectionColor"));
            ((ISolidColorBrush)editor.TextArea.TextView.CurrentLineBackground!).Color
                .Should().Be(Resource("EditorCurrentLineColor"));
            editor.TextArea.SelectionForeground.Should().BeNull("選択中も色分けを保つ");
            ((ISolidColorBrush)editor.TextArea.TextView.CurrentLineBorder!.Brush!).Color.A.Should().Be(0, "部品の既定の枠を出さない");
        }
    }

    [AvaloniaFact(DisplayName = "エディタ内検索の現在の一致は、選択の塗りに隠れず枠が描かれる")]
    public async Task 現在の一致の枠()
    {
        ThemeManager.SetTheme(AppTheme.Light);
        var (window, pane) = await OpenEditorAsync("a.txt", "target x target\n").ConfigureAwait(true);
        var overlay = pane.GetControl<SearchOverlay>("Search");
        overlay.OpenFind();
        overlay.ViewModel.Query = "target";
        overlay.ViewModel.CommitAndFindNext();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        CountPixels(window, Resource("SearchCurrentMatchBorderColor")).Should().BeGreaterThan(40,
            "2pxの枠の画素が見えるはず");
    }

    private static int CountPixels(Window window, Color color)
    {
        using var frame = window.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        var count = 0;
        for (var y = 0; y < buffer.Size.Height; y++)
        {
            var row = new byte[buffer.Size.Width * 4];
            System.Runtime.InteropServices.Marshal.Copy(buffer.Address + (y * buffer.RowBytes), row, 0, row.Length);
            for (var x = 0; x < buffer.Size.Width; x++)
            {
                var p = row.AsSpan(x * 4, 3);
                // RGBA/BGRAのどちらでも判定できるようにする。
                if (p[1] == color.G && ((p[0] == color.R && p[2] == color.B) || (p[0] == color.B && p[2] == color.R))) count++;
            }
        }
        return count;
    }

    [AvaloniaFact(DisplayName = "全文検索は同じ行の一致を1件にまとめ、すべて強調し、長い前置きは省く")]
    public void 全文検索の行のまとめ()
    {
        const string line = "    def 発注が必要な商品を調べる(商品一覧: list[商品]):";
        SearchHit Hit(int column) => new()
        {
            FullPath = "/p/a.py", RelativePath = "a.py", LineNumber = 22,
            LineText = line, ColumnStart = column, MatchLength = 2,
        };
        var first = line.IndexOf("商品", StringComparison.Ordinal);
        var row = new SearchHitViewModel(Hit(first));
        row.AddMatch(Hit(line.IndexOf("商品", first + 2, StringComparison.Ordinal)));
        row.AddMatch(Hit(line.LastIndexOf("商品", StringComparison.Ordinal)));

        row.MatchCount.Should().Be(3);
        row.Segments.Where(s => s.IsMatch).Select(s => s.Text).Should().Equal("商品", "商品", "商品");
        row.Segments[0].Text.Should().Be("…", "一致より前の長い部分は省く");
        row.Segments.TakeWhile(s => !s.IsMatch).Sum(s => s.Text.Length).Should().BeLessThanOrEqualTo(9);

        var group = new SearchFileGroupViewModel("/p/a.py", "a.py");
        group.Hits.Add(row);
        group.HeaderText.Should().Be("a.py (3)", "件数は行の数ではなく一致の数");
    }

    [AvaloniaFact(DisplayName = "全文検索を実行すると、行ごとに1件になり件数は一致の数になる")]
    public async Task 全文検索の実行()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "x x x\ny\nx\n").ConfigureAwait(true);
        var vm = new SearchViewModel(new CrossFileSearchEngine(), new NullDialogService());
        vm.SetContext(new Project { Name = "p", Root = _root }, new Settings());
        vm.Query = "x";
        vm.SearchCommand.Execute(null);
        while (((AsyncRelayCommand)vm.SearchCommand).IsExecuting) await Task.Delay(10).ConfigureAwait(true);

        var group = vm.Groups.Should().ContainSingle().Subject;
        group.Hits.Select(h => h.LineNumber).Should().Equal(1, 3);
        group.HeaderText.Should().Be("a.txt (4)");
        vm.StatusText.Should().Be("4 件（1 ファイル）");

        var view = new SearchView { DataContext = vm };
        var window = _windows.Track(new Window { Width = 400, Height = 500, Content = view });
        window.Show();
        Dispatcher.UIThread.RunJobs();
        view.GetVisualDescendants().OfType<SearchLineTextBlock>().First()
            .Inlines!.OfType<Run>().Count(r => r.Background is not null).Should().Be(3);
    }

    [AvaloniaFact(DisplayName = "クイックオープンは直下のファイルにパスを添えない")]
    public void クイックオープンの直下()
    {
        new QuickOpenResultItem("/p", "README.md").PathHint.Should().BeEmpty();
        new QuickOpenResultItem("/p", "README.md").AutomationName.Should().Be("README.md");
        new QuickOpenResultItem("/p", "src/a.py").PathHint.Should().Be("src/a.py");
    }

    [AvaloniaFact(DisplayName = "コマンドパレットの分類は見出しとして分類ごとに1回だけ出る（絞り込み中も）")]
    public void コマンドパレットの見出し()
    {
        var command = new RelayCommand(() => { });
        PaletteCommandDescriptor Item(string title, string category) => new(title, command, null, null, category);
        var vm = new CommandPaletteViewModel(new[]
        {
            Item("保存", PaletteCategories.File),
            Item("保存した控えを見る", PaletteCategories.History),
            Item("すべて保存", PaletteCategories.File),
        });

        foreach (var query in new[] { "", "保存" })
        {
            vm.Open();
            vm.Query = query;
            var headers = vm.Results.Where(r => r.ShowCategoryHeader).Select(r => r.Category).ToList();
            headers.Should().Equal(PaletteCategories.File, PaletteCategories.History);
            vm.Results[0].Title.Should().Be("保存");
            vm.Close();
        }
    }

    [AvaloniaFact(DisplayName = "色の変更は16進の欄がタブの外に常に出て、入力が色に反映される")]
    public void 色の変更の16進()
    {
        var popup = _windows.Track(new ColorPickerPopup());
        popup.Configure(Color.FromRgb(0x25, 0x63, 0xEB), alphaEnabled: false);
        popup.Show();
        Dispatcher.UIThread.RunJobs();

        var hex = popup.GetControl<TextBox>("HexBox");
        hex.IsEffectivelyVisible.Should().BeTrue();
        hex.Text.Should().Be("#2563EB");

        hex.Focus();
        hex.Text = "#FF8800";
        Dispatcher.UIThread.RunJobs();
        popup.GetControl<ColorView>("Picker").Color.Should().Be(Color.FromRgb(0xFF, 0x88, 0x00));

        popup.GetVisualDescendants().OfType<TabItem>().Select(t => t.Header as string)
            .Should().Equal("色の面", "パレット", "数値");
    }

    private async Task<(Window Window, EditorPane Pane)> OpenEditorAsync(string name, string content)
    {
        var vm = new EditorPaneViewModel(new Settings(), new NullDialogService(), new AvaloniaUiServices());
        vm.SetProject(_root);
        var pane = new EditorPane { DataContext = vm };
        var window = _windows.Track(new Window { Width = 800, Height = 500, Content = pane });
        window.Show();

        var path = Path.Combine(_root, name);
        await File.WriteAllTextAsync(path, content).ConfigureAwait(true);
        (await vm.OpenFileAsync(path, preview: false).ConfigureAwait(true)).IsSuccess.Should().BeTrue();
        Dispatcher.UIThread.RunJobs();
        return (window, pane);
    }
}
