using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Graft.ViewModels;

namespace Graft.Views.SettingsPanels;

/// <summary>
/// 設定画面のタブ1枚（仕様書14章・15章）。DataContextはSettingsViewModelを継承する。
/// 編集欄を離れたとき・Enter・タブを移ったときに、打ちかけを保存する。
/// </summary>
public partial class TemplateSettingsView : UserControl
{
    public TemplateSettingsView()
    {
        InitializeComponent();
        FillViewport.Attach(Scroll, Body, Header, Footer, bodyMinHeight: 260);

        EditorPane.AddHandler(LostFocusEvent, (_, _) => Commit(), RoutingStrategies.Bubble);
        EditorPane.AddHandler(KeyDownEvent, (_, e) =>
        {
            // 複数行の欄の Enter は改行なので、保存の合図にするのは1行の欄だけ。
            if (e.Key == Key.Enter && e.Source is TextBox { AcceptsReturn: false }) Commit();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        DetachedFromVisualTree += (_, _) => Commit();
    }

    private void Commit()
    {
        if (DataContext is not SettingsViewModel viewModel || viewModel.Templates.SelectedTemplate is not { } entry) return;
        _ = SafeHandler.RunAsync("テンプレートの保存", () => viewModel.Templates.CommitAsync(entry));
    }
}
