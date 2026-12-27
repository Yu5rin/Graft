namespace Graft.Core.Update;

/// <summary>配布物と、更新で使うファイル名の約束。</summary>
public static class UpdateFiles
{
    /// <summary>
    /// Windows 版の配布物（zip の中の Graft/ 直下）のファイル一覧。1.3.x の更新処理は中身がちょうどこの6つでないと
    /// 更新を中止するので、増減させてはならない（release.yml もこの一覧で中身を検査する）。
    /// </summary>
    public static readonly IReadOnlyList<string> RequiredFileNames = new[]
    {
        "Graft.exe",
        "av_libglesv2.dll",
        "libHarfBuzzSharp.dll",
        "libSkiaSharp.dll",
        "取扱説明書.md",
        "はじめにお読みください.txt",
    };

    public const string ExecutableName = "Graft.exe";

    /// <summary>1.3.x の更新処理が残す退避ファイルの接尾辞（<see cref="PendingUpdateCleanup"/> が次の起動で消す）。</summary>
    public const string OldFileSuffix = ".old";

    /// <summary>ダウンロードと展開に使う作業フォルダ（%TEMP% 直下）。古いものは次の起動で掃除する。</summary>
    public const string WorkDirectoryRootName = "GraftUpdate";

    /// <summary>導入時に書く「入れたファイルの一覧」。インストーラー・アンインストーラーと同じ名前と書式。</summary>
    public const string ManifestFileName = "graft-files.txt";

    /// <summary>入れ替えの途中を示す目印。残っていれば退避を消さない。</summary>
    public const string MarkerFileName = "graft-updating.txt";

    /// <summary>入れ替えのあいだ古いファイルを退避するフォルダ（導入先の直下）。</summary>
    public const string BackupDirectoryName = "graft-backup";
}
