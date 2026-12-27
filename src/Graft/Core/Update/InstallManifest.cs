using System.Text;

namespace Graft.Core.Update;

/// <summary>
/// 「入れたファイルの一覧」（導入先の graft-files.txt）。UTF-8、1行1件の相対パス（区切りは「/」）、
/// 「#」で始まる行は説明。tools/Install-Graft.ps1 が書き、入れ替えが書き直し、tools/Uninstall-Graft.ps1 が読む。
/// この書式は配った版どうしの約束なので変えないこと。
/// </summary>
public static class InstallManifest
{
    public static IReadOnlyList<string>? Read(string directory)
    {
        var path = Path.Combine(directory, UpdateFiles.ManifestFileName);
        if (!File.Exists(path)) return null;

        var files = new List<string>();
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = raw.Trim().TrimStart('\uFEFF').Replace('\\', '/');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (IsSafeRelativePath(line)) files.Add(line);
        }

        return files;
    }

    public static string Format(IEnumerable<string> relativePaths)
        => "# Graft が入れたファイルの一覧（更新とアンインストールが使います。編集しないでください）\r\n"
            + string.Concat(relativePaths.Order(StringComparer.Ordinal).Select(p => p.Replace('\\', '/') + "\r\n"));

    public static void Write(string directory, IEnumerable<string> relativePaths)
        => File.WriteAllText(Path.Combine(directory, UpdateFiles.ManifestFileName), Format(relativePaths), new UTF8Encoding(true));

    /// <summary>導入先の外へ出ない相対パスで、利用者のデータや更新の管理用ファイルを指さないものか。</summary>
    public static bool IsSafeRelativePath(string path)
    {
        var p = path.Replace('\\', '/');
        if (p.Length == 0 || p.StartsWith('/') || p.Contains(':') || p.Contains('\0')) return false;
        var parts = p.Split('/');
        // Windows は末尾の「.」と空白を無視するので、「data.」のような書き方で保護をすり抜けさせない。
        if (parts.Any(s => s.Length == 0 || s == "." || s == ".." || s.EndsWith('.') || s.EndsWith(' '))) return false;

        var first = parts[0];
        string[] reserved =
        [
            "data", "datapath.txt", UpdatePolicyFile.FileName, UpdateFiles.ManifestFileName,
            UpdateFiles.MarkerFileName, UpdateFiles.BackupDirectoryName,
        ];
        return !reserved.Any(r => string.Equals(first, r, StringComparison.OrdinalIgnoreCase));
    }
}
