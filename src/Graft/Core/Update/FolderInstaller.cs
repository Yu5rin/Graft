using System.Text;

namespace Graft.Core.Update;

/// <summary>入れ替えで使うファイル操作。テストで失敗を差し込むために分けてある。</summary>
public class InstallFileOperations
{
    public virtual void Move(string source, string destination) => File.Move(source, destination);
    public virtual void Copy(string source, string destination) => File.Copy(source, destination, overwrite: false);
    public virtual void Delete(string path) => File.Delete(path);
}

public enum InstallStatus
{
    /// <summary>入れ替えた。退避はまだ残っている（<see cref="FolderInstaller.Commit"/> で消す）。</summary>
    Success,

    /// <summary>何も触らずにやめた。</summary>
    Refused,

    /// <summary>失敗したが、元の状態へ戻した。</summary>
    RolledBack,

    /// <summary>元へ戻せなかった。退避と目印を残してある。</summary>
    Broken,
}

public sealed record InstallResult(InstallStatus Status, string Message = "")
{
    public bool Success => Status == InstallStatus.Success;
}

/// <summary>
/// 導入先のフォルダを新しい版へ入れ替える。
/// ・「入れたファイルの一覧」にあるものと、上書きされるものだけを退避してから写す。利用者が足したファイルは触らない。
/// ・退避を始める前に「入れ替え中」の目印を書き、完了か復元で消す。目印が残っていれば退避を消さない。
/// </summary>
public sealed class FolderInstaller(InstallFileOperations? operations = null)
{
    private const string CompletedWord = "completed";
    private readonly InstallFileOperations _ops = operations ?? new InstallFileOperations();
    private readonly List<string> _moved = new();
    private readonly List<string> _placed = new();
    private string _target = "";

    private string Backup => Path.Combine(_target, UpdateFiles.BackupDirectoryName);
    private string Marker => Path.Combine(_target, UpdateFiles.MarkerFileName);

    /// <summary>入れ替えの途中で止まった形跡があるか。</summary>
    public static bool HasUnfinishedUpdate(string target)
    {
        var marker = Path.Combine(target, UpdateFiles.MarkerFileName);
        try
        {
            return File.Exists(marker) && !File.ReadAllText(marker).StartsWith(CompletedWord, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static string RecoveryGuide(string target)
        => $"Graft の更新が途中で止まっています。{Environment.NewLine}"
            + $"直し方: {Path.Combine(target, UpdateFiles.BackupDirectoryName)} の中のファイルを {target} へ上書きで戻し、"
            + $"{UpdateFiles.MarkerFileName} と {UpdateFiles.BackupDirectoryName} フォルダを削除してください。"
            + "新しい書庫を tools の Install-Graft.ps1 で入れ直しても直せます。data フォルダ（設定と履歴）には触れていません。";

    public InstallResult Install(string target, string stage)
    {
        _target = Path.GetFullPath(target);
        _moved.Clear();
        _placed.Clear();

        List<string> newFiles;
        List<string> targets;
        try
        {
            if (HasUnfinishedUpdate(_target))
            {
                return new InstallResult(InstallStatus.Refused, RecoveryGuide(_target));
            }

            var old = InstallManifest.Read(_target);
            if (old is null)
            {
                return new InstallResult(InstallStatus.Refused, $"入れたファイルの一覧（{UpdateFiles.ManifestFileName}）が無いため、入れ替えません。");
            }

            newFiles = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(stage, f).Replace('\\', '/'))
                .ToList();
            var unsafeFile = newFiles.FirstOrDefault(f => !InstallManifest.IsSafeRelativePath(f));
            if (unsafeFile is not null)
            {
                return new InstallResult(InstallStatus.Refused, $"新しい版に、入れられないファイルが含まれています：{unsafeFile}");
            }

            if (!newFiles.Contains(UpdateFiles.ExecutableName, StringComparer.OrdinalIgnoreCase))
            {
                return new InstallResult(InstallStatus.Refused, $"新しい版に {UpdateFiles.ExecutableName} がありません。");
            }

            targets = old.Concat(newFiles).Append(UpdateFiles.ManifestFileName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(f => File.Exists(Path.Combine(_target, f)))
                .ToList();

            // 目印が無いのに残っている退避は、前回の後片付けに失敗しただけのもの。
            if (Directory.Exists(Backup)) Directory.Delete(Backup, recursive: true);
            if (File.Exists(Marker)) File.Delete(Marker);
            WriteMarker();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new InstallResult(InstallStatus.Refused, $"入れ替えの準備ができませんでした：{ex.Message}");
        }

        try
        {
            foreach (var file in targets)
            {
                var from = Path.Combine(_target, file);
                var to = Path.Combine(Backup, file);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                _ops.Move(from, to);
                _moved.Add(file);
            }

            foreach (var file in newFiles)
            {
                var to = Path.Combine(_target, file);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                _placed.Add(file); // 写しかけのファイルも、戻すときに消す対象にする。
                _ops.Copy(Path.Combine(stage, file), to);
            }

            _placed.Add(UpdateFiles.ManifestFileName);
            InstallManifest.Write(_target, newFiles);
        }
        catch (Exception ex)
        {
            var restored = Restore();
            return restored is null
                ? new InstallResult(InstallStatus.RolledBack, $"ファイルを置き換えられなかったため、元に戻しました：{ex.Message}")
                : new InstallResult(InstallStatus.Broken, $"{ex.Message}／{restored}{Environment.NewLine}{RecoveryGuide(_target)}");
        }

        ClearMarker();
        return new InstallResult(InstallStatus.Success);
    }

    /// <summary>入れ替えた版を起動できたあとに、退避を消す。失敗しても入れ替えは失敗にしない。</summary>
    public void Commit()
    {
        try
        {
            if (!HasUnfinishedUpdate(_target) && Directory.Exists(Backup)) Directory.Delete(Backup, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 次の更新かインストーラーが片付ける。
        }
    }

    /// <summary>入れ替えたあとで取りやめて、元の版へ戻す。</summary>
    public InstallResult Rollback()
    {
        try
        {
            WriteMarker();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目印が書けなくても、戻すことは試す。
        }

        var error = Restore();
        return error is null
            ? new InstallResult(InstallStatus.RolledBack)
            : new InstallResult(InstallStatus.Broken, $"{error}{Environment.NewLine}{RecoveryGuide(_target)}");
    }

    /// <summary>元へ戻す。戻せたら null。1件失敗しても残りは試す。</summary>
    private string? Restore()
    {
        var errors = new List<string>();
        foreach (var file in _placed)
        {
            var path = Path.Combine(_target, file);
            try
            {
                if (File.Exists(path)) _ops.Delete(path);
            }
            catch (Exception ex)
            {
                errors.Add($"{file}: {ex.Message}");
            }
        }

        foreach (var file in _moved)
        {
            try
            {
                _ops.Move(Path.Combine(Backup, file), Path.Combine(_target, file));
            }
            catch (Exception ex)
            {
                errors.Add($"{file}: {ex.Message}");
            }
        }

        if (errors.Count > 0) return $"元に戻せないファイルがあります（{string.Join("; ", errors)}）";

        ClearMarker();
        Commit();
        return null;
    }

    private void WriteMarker()
        => File.WriteAllText(Marker, "in-progress" + Environment.NewLine + RecoveryGuide(_target), new UTF8Encoding(true));

    private void ClearMarker()
    {
        try
        {
            File.Delete(Marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 消せないときは「済み」と書き換える。次の起動で誤って警告しないため。
            try { File.WriteAllText(Marker, CompletedWord); }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
        }
    }
}
