using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Graft.Core;
using Graft.Core.Update;
using Graft.Infra;
using Graft.Platform;
using Graft.Platform.Null;

namespace Graft.ViewModels;

/// <summary>
/// <see cref="SettingsViewModel"/> の分割ファイル。更新の確認と入れ替えの流れ（方式は Yu5rin/Sash と同じ）。
/// ・起動時の確認は、見つかっても小窓を出さず、画面上の帯のボタンだけを出す。失敗は記録だけする。
/// ・手動の確認は結果を知らせ、新しい版があれば小窓を出す。
/// ・入れ替えは、ダウンロード → 照合（SHA256）→ 展開 → 新しい版を「適用する役」として起動 → 本体は終了。
/// </summary>
public sealed partial class SettingsViewModel
{
    private IUpdateTransport _updateTransport = null!;
    private IExternalLinkLauncher _externalLinks = null!;
    private UpdatePolicyFile? _updatePolicy;
    private UpdateRelease? _availableUpdate;
    private UpdateNotice? _updateNotice;
    private bool _isUpdateBusy;
    private bool _isInstallingUpdate;
    private string? _updateStatusMessage;

    // ---- テストと StartupCoordinator が差し替える口 ----

    /// <summary>未保存の編集などを確かめる。false なら更新しない。</summary>
    public Func<Task<bool>>? ConfirmUnsavedDocumentsAsync { get; set; }

    /// <summary>途中でやめられない処理（適用・VBA への書き込みなど）があれば、その名前。</summary>
    public Func<string?>? UpdateBusyReason { get; set; }

    /// <summary>未保存の編集の状態を表す文字列。ダウンロードの前後で変わっていたら中止する。</summary>
    public Func<string>? DocumentStateSnapshot { get; set; }

    internal Func<string?> InstallDirectoryResolver { get; set; } = () => AppRestart.TryResolveExecutableDirectory();

    internal Func<string?, string?> CannotInstallReason { get; set; } = directory =>
        UpdateInstallability.Reason(directory, Environment.ProcessPath, OperatingSystem.IsWindows(), IsDevelopmentBuild);

    /// <summary>展開した新しい版を「適用する役」として起動し、引き受けの合図まで待つ。</summary>
    internal Func<string, string, string, Task> LaunchApplyAsync { get; set; } = null!;

    internal Func<string, string?>? ReadExecutableVersion { get; set; }

    private static bool IsDevelopmentBuild =>
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>入れ替えを始められた。本体は後始末をして終了する（未保存の確認は済んでいる）。</summary>
    public event EventHandler? ExitForUpdateRequested;

    public event EventHandler<UpdateNotice?>? UpdateNoticeChanged;

    /// <summary>帯のボタンに出す版（無ければ null）が変わった。</summary>
    public event EventHandler<string?>? AvailableUpdateChanged;

    // ---- 画面の値 ----

    public AsyncRelayCommand CheckForUpdateNowCommand { get; private set; } = null!;

    public bool IsUpdateBusy { get => _isUpdateBusy; private set => SetProperty(ref _isUpdateBusy, value); }

    /// <summary>ファイルを入れ替える準備の最中。このあいだはウィンドウを閉じさせない。</summary>
    public bool IsInstallingUpdate { get => _isInstallingUpdate; private set => SetProperty(ref _isInstallingUpdate, value); }

    public string? UpdateStatusMessage { get => _updateStatusMessage; private set => SetProperty(ref _updateStatusMessage, value); }

    public string CurrentVersionText => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "不明";

    public string CurrentVersionLine => $"いまの版：{CurrentVersionText}";

    /// <summary>管理者の設定があるときの説明（無ければ null）。</summary>
    public string? UpdatePolicyNotice => _updatePolicy switch
    {
        null => null,
        { Disabled: true } => $"管理者の設定（{UpdatePolicyFile.FileName}）により、更新は止められています。",
        _ => $"管理者の設定（{UpdatePolicyFile.FileName}）が優先されます。",
    };

    public bool IsUpdateEnabled => _updatePolicy?.Disabled != true;
    public bool IsUpdateCheckOnStartupEditable => IsUpdateEnabled && _updatePolicy?.CheckOnStartup is null;
    public bool IsUpdateSourceEditable => IsUpdateEnabled && _updatePolicy?.Source is null;

    /// <summary>確認先の入力の誤り（無ければ null）。誤った値は保存しない。</summary>
    public string? UpdateSourceError
    {
        get
        {
            try
            {
                UpdateSource.Parse(_updateCheckUrl);
                return null;
            }
            catch (FormatException ex)
            {
                return ex.Message;
            }
        }
    }

    private void InitializeUpdateFeature(IExternalLinkLauncher? externalLinks, IUpdateTransport? transport)
    {
        _externalLinks = externalLinks ?? new NullExternalLinkLauncher();
        _updateTransport = transport ?? new UpdateTransport();
        _updatePolicy = UpdatePolicyFile.Load(_exeDirectory);
        LaunchApplyAsync = (stage, target, from) => ApplyLauncher.LaunchAsync(stage, target, from, UpdateLogFile);
        CheckForUpdateNowCommand = new AsyncRelayCommand(
            CheckForUpdateNowAsync, () => !_isUpdateBusy && IsUpdateEnabled, context: "更新の確認");
    }

    private string UpdateLogFile => Path.Combine(_appPaths.LogsDirectory, "update.log");

    private void SetUpdateNotice(UpdateNotice? notice)
    {
        _updateNotice = notice;
        UpdateStatusMessage = notice?.Text;
        UpdateNoticeChanged?.Invoke(this, notice);
    }

    public void DismissUpdateNotice()
    {
        _updateNotice = null;
        UpdateNoticeChanged?.Invoke(this, null);
    }

    private void SetAvailableUpdate(UpdateRelease? release)
    {
        _availableUpdate = release;
        AvailableUpdateChanged?.Invoke(this, release?.Version);
    }

    private UpdateSource ResolveUpdateSource()
        => UpdateSource.Parse(_updatePolicy?.Source ?? _updateCheckUrl);

    private async Task<UpdateCheckResult> RunCheckAsync(string trigger)
    {
        UpdateCheckResult result;
        try
        {
            var source = ResolveUpdateSource();
            if (source.Kind != UpdateSourceKind.Folder)
            {
                var url = source.Kind == UpdateSourceKind.GitHub ? source.AtomUrl : source.Location;
                Logger?.Info("update", $"{trigger}: 通信環境: {NetworkEnvironmentLog.Describe(url)}");
            }

            result = await new UpdateChecker(_updateTransport).CheckAsync(source, CurrentVersionText).ConfigureAwait(true);
        }
        catch (FormatException ex)
        {
            result = new UpdateCheckResult(UpdateCheckStatus.Error, Error: ex.Message);
        }

        var summary = result.Status switch
        {
            UpdateCheckStatus.Available => $"新しい版 {result.Release!.Version} があります",
            UpdateCheckStatus.UpToDate => "最新の版です",
            UpdateCheckStatus.Preparing => "配布物を準備しているところです",
            _ => $"確認できませんでした（{result.Error}）",
        };
        var line = $"{trigger}: {summary}（いまの版 {CurrentVersionText}）{(result.Detail is null ? "" : " 詳細: " + result.Detail)}";
        if (result.Status == UpdateCheckStatus.Error) Logger?.Warn("update", line);
        else Logger?.Info("update", line);
        return result;
    }

    /// <summary>
    /// 起動時の処理。更新した直後なら知らせて終わり。前回の入れ替えが途中で止まっていれば直し方を知らせる。
    /// それ以外は、設定がオンのときだけ確認し、見つかれば帯のボタンを出すだけにする。
    /// </summary>
    /// <param name="isRestartLaunch">Graft が自分で再起動した起動か。そのときは確認しない。</param>
    /// <param name="updatedFrom">更新した直後なら元の版。</param>
    /// <param name="isSpecialLaunch">テストや開発用の起動。通信しない。</param>
    public async Task CheckForUpdateOnStartupAsync(bool isRestartLaunch, string? updatedFrom = null, bool isSpecialLaunch = false)
    {
        var directory = InstallDirectoryResolver();
        if (directory is not null && FolderInstaller.HasUnfinishedUpdate(directory))
        {
            var guide = FolderInstaller.RecoveryGuide(directory);
            Logger?.Warn("update", guide);
            await _dialogService.ShowMessageAsync("更新が途中で止まっています", guide).ConfigureAwait(true);
        }

        if (updatedFrom is not null)
        {
            Logger?.Info("update", $"{updatedFrom} から {CurrentVersionText} に更新しました。");
            SetUpdateNotice(new UpdateNotice($"Graft を {updatedFrom} から {CurrentVersionText} に更新しました"));
            return;
        }

        var enabled = _updatePolicy?.CheckOnStartup ?? _updateCheckOnStartup;
        if (isRestartLaunch || isSpecialLaunch || !IsUpdateEnabled || !enabled)
        {
            Logger?.Info("update", "起動時の更新確認はしません（自己再起動・テスト用の起動・設定でオフのいずれか）。");
            return;
        }

        var result = await RunCheckAsync("起動時の更新確認").ConfigureAwait(true);
        if (result.Status == UpdateCheckStatus.Available) SetAvailableUpdate(result.Release);
    }

    private async Task CheckForUpdateNowAsync()
    {
        if (!IsUpdateEnabled) return;

        UpdateRelease? offer = null;
        IsUpdateBusy = true;
        try
        {
            SetUpdateNotice(new UpdateNotice("更新を確認しています…"));
            var result = await RunCheckAsync("手動の更新確認").ConfigureAwait(true);
            switch (result.Status)
            {
                case UpdateCheckStatus.Available:
                    offer = result.Release;
                    SetAvailableUpdate(offer);
                    SetUpdateNotice(null);
                    break;
                case UpdateCheckStatus.UpToDate:
                    SetAvailableUpdate(null);
                    SetUpdateNotice(new UpdateNotice($"最新の版です（{CurrentVersionText}）"));
                    break;
                case UpdateCheckStatus.Preparing:
                    SetUpdateNotice(new UpdateNotice("配布物を準備しているところです"));
                    break;
                default:
                    SetUpdateNotice(new UpdateNotice($"更新を確認できませんでした：{result.Error}", IsError: true));
                    break;
            }
        }
        finally
        {
            IsUpdateBusy = false;
        }

        if (offer is not null) await OfferUpdateAsync(offer).ConfigureAwait(true);
    }

    /// <summary>帯のボタンから。</summary>
    public Task ShowAvailableUpdateAsync()
        => _availableUpdate is { } release && !_isUpdateBusy ? OfferUpdateAsync(release) : Task.CompletedTask;

    private async Task OfferUpdateAsync(UpdateRelease release)
    {
        if (_isUpdateBusy) return;
        IsUpdateBusy = true;
        try
        {
            var directory = InstallDirectoryResolver();
            var reason = CannotInstallReason(directory);
            var choice = await _dialogService.ShowUpdateOfferAsync(
                new UpdateOffer(CurrentVersionText, release.Version, release.Notes, reason)).ConfigureAwait(true);
            if (choice == UpdateOfferChoice.OpenPage) await OpenDistributionPageAsync(release.PageUrl).ConfigureAwait(true);
            else if (choice == UpdateOfferChoice.Install && reason is null) await InstallUpdateAsync(release, directory!).ConfigureAwait(true);
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    private async Task OpenDistributionPageAsync(string page)
    {
        if (!page.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // 共有フォルダはファイル管理の画面で開く。
            PlatformServices.Current.FileManager.Reveal(page);
            return;
        }

        if (!await ExternalLinkConfirmation.TryConfirmAndOpenHttpsAsync(_dialogService, _externalLinks, page, "配布元を開きますか？").ConfigureAwait(true))
        {
            Logger?.Info("update", $"配布元を開きませんでした：{page}");
        }
    }

    private string? CurrentBusyReason() => UpdateBusyReason?.Invoke() ?? (IsBusy ? "データ保存先の移行" : null);

    private async Task InstallUpdateAsync(UpdateRelease release, string directory)
    {
        if (CurrentBusyReason() is { } busy)
        {
            await _dialogService.ShowMessageAsync("Graft", $"{busy}が実行中のため、更新を始められません。終わってから、もう一度お試しください。").ConfigureAwait(true);
            return;
        }

        // 保存の確認は、ダウンロードの前に済ませる。
        if (ConfirmUnsavedDocumentsAsync is { } confirm && !await confirm().ConfigureAwait(true)) return;
        // 設定画面の書きかけ（保存できないテンプレートなど）も同じ。終了のときは確認せずに閉じる。
        await FlushPendingSaveAsync().ConfigureAwait(true);
        if (await ConfirmCloseAsync().ConfigureAwait(true) is not null) return;
        await FlushPendingSaveAsync().ConfigureAwait(true);

        var before = DocumentStateSnapshot?.Invoke();
        var work = Path.Combine(Path.GetTempPath(), UpdateFiles.WorkDirectoryRootName, Guid.NewGuid().ToString("N"));
        var progressDialog = _dialogService.ShowUpdateProgress("ダウンロードと照合をしています。終わると Graft が再起動します…");
        IsInstallingUpdate = true;
        var started = false;
        string? failure = null;
        try
        {
            var progress = new Progress<double>(progressDialog.Report);
            var stage = await new UpdatePackage(_updateTransport, ReadExecutableVersion)
                .PrepareAsync(release, work, progress, CancellationToken.None).ConfigureAwait(true);

            if (CurrentBusyReason() is { } nowBusy) throw new UpdateException($"ダウンロードの間に{nowBusy}が始まったため、中止しました。");
            if (before != DocumentStateSnapshot?.Invoke()) throw new UpdateException("ダウンロードの間に編集内容が変わったため、中止しました。");

            Logger?.Info("update", $"{release.Version} への入れ替えを始めます。");
            await LaunchApplyAsync(stage, directory, CurrentVersionText).ConfigureAwait(true);
            started = true;
        }
        catch (Exception ex)
        {
            Logger?.Error("update", $"更新できませんでした: {ex}");
            failure = ex is UpdateException ? ex.Message : ExceptionMessages.Describe(ex);
        }
        finally
        {
            progressDialog.Dispose();
            IsInstallingUpdate = false;
        }

        if (started)
        {
            // 作業フォルダには適用する役が入っているので消さない（次の起動で掃除される）。
            ExitForUpdateRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        try
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 次の起動の掃除に任せる。
        }

        SetUpdateNotice(new UpdateNotice($"更新できませんでした：{failure}", IsError: true));
        await _dialogService.ShowMessageAsync("Graft", $"更新できませんでした：{failure}").ConfigureAwait(true);
    }
}
