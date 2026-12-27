using System.IO;
using Graft.Core;
using Graft.Core.Update;
using Graft.Platform.Windows;

using Graft.Infra;

namespace Graft;

/// <summary>
/// 画面の部品（入れ替える DLL）を読み込む前に行う、更新まわりの分岐と二重起動の判定（Windows のみ）。
/// </summary>
public static class StartupGate
{
    private static SingleInstanceGuard? _running;

    /// <summary>このまま起動を続けるなら null。終えるなら終了コード。</summary>
    public static int? Enter(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var exe = Environment.ProcessPath;
        var directory = exe is null ? null : Path.GetDirectoryName(exe);
        if (directory is null) return null;

        // 「適用する役」は、二重起動の判定やライブラリの読み込みより前に分ける。
        if (ApplyArguments.IsApply(args))
        {
            var parsed = ApplyArguments.Parse(args);
            if (parsed is null) return 2;
            return ApplyRole.Run(parsed, directory, new WindowsApplyHost(parsed.LogFile));
        }

        using (var probe = SingleInstanceGuard.TryAcquire(UpdateLocks.Updating(directory)))
        {
            if (probe is null)
            {
                NativeMessageBox.Show("Graft を更新しています。少し待ってから、もう一度起動してください。");
                return 0;
            }
        }

        // 自己再起動では、旧プロセスが錠を手放すのを少し待つ。
        var isRestart = AppRestart.IsRestartLaunch(args);
        for (var attempt = 0; ; attempt++)
        {
            _running = SingleInstanceGuard.TryAcquire(UpdateLocks.Running(directory));
            if (_running is not null) return null;
            if (!isRestart || attempt >= 20) break;
            Thread.Sleep(SingleInstanceAcquireRetry.DefaultRetryDelay);
        }

        new WindowsSingleInstanceGuard().ActivateExistingInstance("Graft");
        return 0;
    }

    /// <summary>自己再起動で次のプロセスを起こす前に、起動中の錠を手放す（取ったのと同じスレッドで呼ぶこと）。</summary>
    public static void Release()
    {
        _running?.Dispose();
        _running = null;
    }
}
