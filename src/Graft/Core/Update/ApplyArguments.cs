using System.Globalization;

namespace Graft.Core.Update;

/// <summary>
/// 更新用の起動引数。導入済みの版が、ダウンロードした新しい版へ渡すので、<b>後の版で名前や意味を変えないこと</b>
/// （増やすのはよい。知らない引数は読み飛ばす）。合図の名前は <see cref="ReadyEventPrefix"/> で始まる Windows の名前付きイベント。
///
///   Graft.exe --apply-update &lt;導入先&gt; --parent &lt;PID&gt; --from &lt;元の版&gt; --ready &lt;合図の名前&gt; [--log &lt;ログのファイル&gt;]
///   Graft.exe --updated-from &lt;元の版&gt; --graft-restarted        （入れ替えた版の起動）
/// </summary>
public sealed record ApplyArguments(string Target, int ParentProcessId, string FromVersion, string ReadyEventName, string? LogFile = null)
{
    public const string ApplySwitch = "--apply-update";
    public const string UpdatedFromSwitch = "--updated-from";
    public const string ReadyEventPrefix = @"Local\Graft.Update.Ready.";

    public IReadOnlyList<string> ToArgumentList()
    {
        List<string> list =
        [
            ApplySwitch, Target, "--parent", ParentProcessId.ToString(CultureInfo.InvariantCulture),
            "--from", FromVersion, "--ready", ReadyEventName,
        ];
        if (LogFile is not null) list.AddRange(["--log", LogFile]);
        return list;
    }

    public static bool IsApply(IReadOnlyList<string> args) => args.Count > 0 && args[0] == ApplySwitch;

    public static ApplyArguments? Parse(IReadOnlyList<string> args)
    {
        if (!IsApply(args)) return null;
        var target = Value(args, ApplySwitch);
        var from = Value(args, "--from");
        var ready = Value(args, "--ready");
        return target is not null && from is not null && ready is not null
            && int.TryParse(Value(args, "--parent"), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            ? new ApplyArguments(target, pid, from, ready, Value(args, "--log"))
            : null;
    }

    public static string? Value(IReadOnlyList<string>? args, string name)
    {
        if (args is null) return null;
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == name) return args[i + 1];
        }

        return null;
    }
}
