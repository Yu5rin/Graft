using System.Windows.Input;

namespace Graft.ViewModels;

/// <summary>
/// <see cref="ShellViewModel"/> の分割ファイル。更新の表示（画面上の帯の「新しい版があります」ボタンと、
/// 画面下のお知らせ）。内容を決めるのは <see cref="SettingsViewModel"/> で、ここは表示へ移すだけ
/// （ViewModel どうしを直接つながず、StartupCoordinator がイベントで橋渡しする）。
/// </summary>
public sealed partial class ShellViewModel
{
    private UpdateNotice? _updateNotice;
    private string? _availableUpdateVersion;

    public bool HasUpdateNotice => _updateNotice is not null;
    public bool IsUpdateNoticeError => _updateNotice?.IsError == true;
    public string UpdateNoticeText => _updateNotice?.Text ?? string.Empty;
    public string UpdateNoticeDetail => _updateNotice?.Detail ?? _updateNotice?.Text ?? string.Empty;

    public bool HasAvailableUpdate => _availableUpdateVersion is not null;
    public string AvailableUpdateText => _availableUpdateVersion is { } v ? $"新しい版 {v} があります" : string.Empty;

    /// <summary>「新しい版があります」ボタン。</summary>
    public ICommand ShowUpdateCommand { get; private set; } = null!;

    /// <summary>お知らせの「×」。</summary>
    public ICommand DismissUpdateNoticeCommand { get; private set; } = null!;

    public event EventHandler? ShowUpdateRequested;

    public event EventHandler? UpdateNoticeDismissRequested;

    private void InitializeUpdateNotice()
    {
        ShowUpdateCommand = new RelayCommand(() => ShowUpdateRequested?.Invoke(this, EventArgs.Empty));
        DismissUpdateNoticeCommand = new RelayCommand(() => UpdateNoticeDismissRequested?.Invoke(this, EventArgs.Empty));
    }

    public void SetUpdateNotice(UpdateNotice? notice)
    {
        _updateNotice = notice;
        OnPropertyChanged(nameof(HasUpdateNotice));
        OnPropertyChanged(nameof(IsUpdateNoticeError));
        OnPropertyChanged(nameof(UpdateNoticeText));
        OnPropertyChanged(nameof(UpdateNoticeDetail));
    }

    public void SetAvailableUpdate(string? version)
    {
        _availableUpdateVersion = version;
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(AvailableUpdateText));
    }
}
