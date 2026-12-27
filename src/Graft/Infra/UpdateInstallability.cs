using Graft.Core.Update;

namespace Graft.Infra;

/// <summary>この場所の Graft を、自分で入れ替えられるか。</summary>
public static class UpdateInstallability
{
    /// <summary>入れ替えられるなら null、そうでなければ利用者向けの理由。</summary>
    public static string? Reason(string? installDirectory, string? executablePath, bool isWindows, bool isDevelopmentBuild)
    {
        if (!isWindows)
        {
            return "このOSでは自動で入れ替えられません。配布元から新しい版をダウンロードしてください。";
        }

        if (isDevelopmentBuild || installDirectory is null
            || !string.Equals(System.IO.Path.GetFileName(executablePath), UpdateFiles.ExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return "開発中のビルドのため、自分では入れ替えません。";
        }

        if (FolderInstaller.HasUnfinishedUpdate(installDirectory)) return FolderInstaller.RecoveryGuide(installDirectory);

        if (!System.IO.File.Exists(System.IO.Path.Combine(installDirectory, UpdateFiles.ManifestFileName)))
        {
            return "入れたファイルの一覧がないため、自分では入れ替えられません。"
                + "一度、配布元の Install-Graft.ps1 で入れ直すと、次からは自動で入れ替えられます（設定とデータは残ります）。";
        }

        if (!AppPaths.CanWriteToDirectory(installDirectory))
        {
            return "Graft のフォルダへ書き込めないため、自分では入れ替えられません。";
        }

        return null;
    }
}
