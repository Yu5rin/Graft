namespace Graft.Core.Update;

/// <summary>「適用する役」が使う、OS に触れる操作。</summary>
public interface IApplyHost
{
    /// <summary>更新中の錠を取る。取れなければ null。破棄で手放す。</summary>
    IDisposable? TryAcquireUpdateLock(string target);

    /// <summary>旧版へ「引き受けた」と合図する。</summary>
    void SignalReady(string eventName);

    bool WaitForExit(int processId, TimeSpan timeout);

    /// <summary>導入先から動いている、自分以外のプロセスの名前。場所を調べられないものは数えない。</summary>
    IReadOnlyList<string> OtherProcessesIn(string target);

    void Start(string executable, IReadOnlyList<string> arguments);

    /// <summary>利用者へ知らせる（閉じるまで待つ）。</summary>
    void Notify(string message);

    void Log(string message);
}

/// <summary>
/// ダウンロードして展開した新しい版が、導入先を入れ替える役（<c>--apply-update</c>）。
/// 画面の部品やライブラリを読み込む前に <c>Program.Main</c> から呼ぶ。
///
/// どの失敗でも理由を知らせてから旧版を起動し直す（合図より前の失敗は、まだ旧版が動いているので、
/// 理由を作業フォルダへ書いて終了し、旧版に表示させる）。
/// </summary>
public static class ApplyRole
{
    public static readonly TimeSpan ParentExitTimeout = TimeSpan.FromSeconds(90);
    public const string ErrorFileName = "apply-error.txt";

    /// <param name="stage">展開した新しい版のフォルダ（この役の実行ファイルがある場所）。</param>
    public static int Run(ApplyArguments args, string stage, IApplyHost host, FolderInstaller? installer = null)
    {
        installer ??= new FolderInstaller();
        var target = args.Target;
        var executable = Path.Combine(target, UpdateFiles.ExecutableName);
        IDisposable? updateLock = null;
        var signaled = false;
        var parentExited = false;

        try
        {
            host.Log($"適用: {args.FromVersion} → {stage} を {target} へ");
            updateLock = host.TryAcquireUpdateLock(target);
            if (updateLock is null) return FailBeforeSignal("別の更新が進んでいます。");
            if (InstallManifest.Read(target) is null) return FailBeforeSignal("入れたファイルの一覧がありません。");
            if (FolderInstaller.HasUnfinishedUpdate(target)) return FailBeforeSignal(FolderInstaller.RecoveryGuide(target));

            host.SignalReady(args.ReadyEventName);
            signaled = true;

            if (!host.WaitForExit(args.ParentProcessId, ParentExitTimeout))
            {
                host.Log("適用: 旧版が終了しませんでした。");
                Release(); // 通知を閉じるまで錠を持つと、終了して起動し直した利用者が「更新中」で止められる。
                host.Notify("Graft が終了しなかったため、更新を中止しました。");
                return 1; // 旧版はまだ動いているので起動しない。
            }

            parentExited = true;

            var others = host.OtherProcessesIn(target);
            if (others.Count > 0)
            {
                return FailAfterExit($"ほかのプロセス（{string.Join("、", others)}）が動いているため、更新を中止しました。終了してから、もう一度お試しください。");
            }

            var result = installer.Install(target, stage);
            host.Log($"適用: {result.Status} {result.Message}");
            if (!result.Success)
            {
                return FailAfterExit($"更新できませんでした。{result.Message}");
            }

            Release(); // 起動し直す前に手放す（持ったままだと、起動した版が「更新中」とみなして終わる）。
            try
            {
                host.Start(executable, [ApplyArguments.UpdatedFromSwitch, args.FromVersion, Infra.AppRestart.RestartLaunchArgument]);
            }
            catch (Exception ex)
            {
                host.Log($"適用: 新しい版を起動できません: {ex}");
                updateLock = host.TryAcquireUpdateLock(target);
                var rolledBack = installer.Rollback();
                return FailAfterExit($"新しい版を起動できなかったため、元の版へ戻しました。{ex.Message} {rolledBack.Message}");
            }

            installer.Commit();
            return 0;
        }
        catch (Exception ex)
        {
            host.Log($"適用: 想定外の失敗: {ex}");
            var message = $"更新できませんでした。{ex.Message}";
            if (!signaled) return FailBeforeSignal(message);
            if (parentExited) return FailAfterExit(message);
            host.Notify(message);
            return 1;
        }
        finally
        {
            Release();
        }

        void Release()
        {
            updateLock?.Dispose();
            updateLock = null;
        }

        int FailBeforeSignal(string message)
        {
            host.Log($"適用: 中止（合図の前）: {message}");
            try { File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(stage))!, ErrorFileName), message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return 1;
        }

        int FailAfterExit(string message)
        {
            host.Log($"適用: 失敗: {message}");
            try { host.Notify(message); }
            catch (Exception ex) { host.Log($"適用: 通知を出せません: {ex.Message}"); }

            Release();
            try { host.Start(executable, [Infra.AppRestart.RestartLaunchArgument]); }
            catch (Exception ex)
            {
                host.Log($"適用: 旧版を起動し直せません: {ex}");
                host.Notify($"Graft を起動し直せませんでした。{executable} を手で起動してください。（{ex.Message}）");
            }

            return 1;
        }
    }
}
