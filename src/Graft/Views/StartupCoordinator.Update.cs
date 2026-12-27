using Graft.ViewModels;

namespace Graft.Views;

/// <summary>
/// <see cref="StartupCoordinator"/> の分割ファイル。更新の流れを持つ <see cref="SettingsViewModel"/> と、
/// 表示する <see cref="ShellViewModel"/>・<see cref="ShellWindow"/> の橋渡し。
/// </summary>
public sealed partial class StartupCoordinator
{
    private void WireUpdate(SettingsViewModel settings, ShellViewModel shell, ShellWindow window)
    {
        settings.UpdateNoticeChanged += (_, notice) => shell.SetUpdateNotice(notice);
        settings.AvailableUpdateChanged += (_, version) => shell.SetAvailableUpdate(version);
        shell.UpdateNoticeDismissRequested += (_, _) => settings.DismissUpdateNotice();
        shell.ShowUpdateRequested += (_, _) => _ = settings.ShowAvailableUpdateAsync().ContinueWith(
            task => _logger?.Error("update", $"更新の案内に失敗しました: {task.Exception!.GetBaseException()}"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

        settings.ConfirmUnsavedDocumentsAsync = async () =>
            await shell.Editor.ConfirmSaveBeforeExitAsync(forUpdate: true).ConfigureAwait(true)
            && await shell.ConfirmVbaUnpushedBeforeExitAsync().ConfigureAwait(true);
        settings.UpdateBusyReason = () => shell.Graft.IsApplyInProgress ? "パッチの適用"
            : shell.Graft.IsVbaWriting ? "Excel への書き込み"
            : null;
        settings.DocumentStateSnapshot = () => shell.Editor.DescribeUnsavedContents();
        window.IsUpdateInstalling = () => settings.IsInstallingUpdate;
        settings.ExitForUpdateRequested += (_, _) => window.CloseForUpdate();
    }
}
