using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Graft.ViewModels;

namespace Graft.Views.SettingsPanels;

/// <summary>
/// 設定画面の「VBA 連携」タブ（仕様書_VBA連携 8章）。DataContext は <see cref="ViewModels.SettingsViewModel"/>。
/// 項目の有効・無効はすべて XAML のバインディングで行う。ここで持つのは、「詳しい調整」の中の欄に
/// 検証の問題があるときに折りたたみを開くことだけ（開閉は画面の状態なので ViewModel には持たせない。
/// 設定画面を開き直すと、また閉じた状態から始まる）。
/// </summary>
public partial class VbaSettingsView : UserControl
{
    private SettingsViewModel? _viewModel;

    public VbaSettingsView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // ViewModel は設定画面より長生きするので、画面に載っている間だけ購読する。
        _viewModel = DataContext as SettingsViewModel;
        if (_viewModel is null) return;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        OpenDetailIfNeeded();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.HasVbaDetailIssue)) OpenDetailIfNeeded();
    }

    private void OpenDetailIfNeeded()
    {
        if (_viewModel?.HasVbaDetailIssue == true) VbaDetailExpander.IsExpanded = true;
    }
}
