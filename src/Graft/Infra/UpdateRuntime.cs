using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Graft.Core;
using Graft.Core.Update;

namespace Graft.Infra;

/// <summary>導入先ごとの錠。更新と二重起動の排他に使う。</summary>
public static class UpdateLocks
{
    /// <summary>「適用する役」が、旧版が終わる前から持つ。起動した版はこれが取れないあいだは起動しない。</summary>
    public static string Updating(string installDirectory)
        => SingleInstanceGuard.BuildInstanceScopedName("Graft.Updating.", installDirectory);

    /// <summary>起動中の版が持つ。入れ替える DLL を読み込む前に二重起動を判定するために使う。</summary>
    public static string Running(string installDirectory)
        => SingleInstanceGuard.BuildInstanceScopedName("Graft.Running.", installDirectory);
}

/// <summary>更新の記録（ログのフォルダの update.log）。資格情報は書かない。</summary>
public static class UpdateLog
{
    public static void Write(string? path, string message)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
            File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 記録できなくても更新は続ける。
        }
    }
}

/// <summary>画面の部品を読み込む前にも使える、Windows 標準のメッセージボックス。</summary>
[SupportedOSPlatform("windows")]
public static class NativeMessageBox
{
    private const uint IconInformation = 0x40;
    private const uint SetForeground = 0x10000;

    public static void Show(string message) => _ = MessageBoxW(IntPtr.Zero, message, "Graft", IconInformation | SetForeground);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}

/// <summary>「適用する役」の Windows 実装。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsApplyHost(string? logFile) : IApplyHost
{
    public IDisposable? TryAcquireUpdateLock(string target) => SingleInstanceGuard.TryAcquire(UpdateLocks.Updating(target));

    public void SignalReady(string eventName)
    {
        using var ready = EventWaitHandle.OpenExisting(eventName);
        ready.Set();
    }

    public bool WaitForExit(int processId, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.WaitForExit(timeout);
        }
        catch (ArgumentException)
        {
            return true; // もう終了している。
        }
    }

    public IReadOnlyList<string> OtherProcessesIn(string target)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)) + Path.DirectorySeparatorChar;
        var found = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId) continue;
                    var path = process.MainModule?.FileName;
                    if (path is not null && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add($"{process.ProcessName}（{process.Id}）");
                    }
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                    or NotSupportedException or UnauthorizedAccessException)
                {
                    // 管理者として動いている・別の利用者のプロセスは場所を読めない。数えない
                    // （同じ導入先で実際に使われていれば、置き換えが失敗して元に戻る）。
                }
            }
        }

        return found;
    }

    public void Start(string executable, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("プロセスを起動できませんでした。");
    }

    public void Notify(string message) => NativeMessageBox.Show(message);

    public void Log(string message) => UpdateLog.Write(logFile, message);
}

/// <summary>
/// 本体側: 展開した新しい版を「適用する役」として起動し、<b>引き受けた合図を受けるまで</b>待つ
/// （一定時間生きているかで判断しない）。合図が来たら本体は終了してよい。
/// </summary>
public static class ApplyLauncher
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(60);

    public static async Task LaunchAsync(string stage, string target, string fromVersion, string? logFile, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) throw new UpdateException("このOSでは自動で入れ替えられません。");

        var eventName = ApplyArguments.ReadyEventPrefix + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(initialState: false, EventResetMode.ManualReset, eventName);
        var info = new ProcessStartInfo(Path.Combine(stage, UpdateFiles.ExecutableName)) { UseShellExecute = false, WorkingDirectory = stage };
        foreach (var argument in new ApplyArguments(target, Environment.ProcessId, fromVersion, eventName, logFile).ToArgumentList())
        {
            info.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("プロセスを起動できませんでした。");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new UpdateException($"新しい版を起動できなかったため、いまの版のまま続けます。{ex.Message}", ex);
        }

        using (process)
        {
            var deadline = DateTime.UtcNow + SignalTimeout;
            while (!ready.WaitOne(0))
            {
                if (process.HasExited)
                {
                    if (ready.WaitOne(0)) return;
                    var errorFile = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(stage))!, ApplyRole.ErrorFileName);
                    var reason = File.Exists(errorFile) ? await File.ReadAllTextAsync(errorFile, ct).ConfigureAwait(true) : "新しい版が起動できませんでした。";
                    throw new UpdateException($"{reason} いまの版のまま続けます。");
                }

                if (DateTime.UtcNow > deadline)
                {
                    TryKill(process);
                    throw new UpdateException("新しい版からの応答がないため、いまの版のまま続けます。");
                }

                await Task.Delay(100, ct).ConfigureAwait(true);
            }
        }
    }

    private static void TryKill(Process process)
    {
        try { process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
