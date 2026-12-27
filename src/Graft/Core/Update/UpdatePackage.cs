using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Graft.Core.Update;

/// <summary>更新を中止する理由（文言は利用者向け）。</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>配布物を取得し、照合し、作業フォルダへ展開して確かめる。導入先には触れない。</summary>
public sealed class UpdatePackage(IUpdateTransport transport, Func<string, string?>? readExecutableVersion = null)
{
    private readonly Func<string, string?> _readVersion = readExecutableVersion ?? ReadExecutableVersion;

    public static string? ReadExecutableVersion(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return info.ProductVersion ?? info.FileVersion;
    }

    /// <summary>成功すると、展開した新しい版のフォルダ（Graft.exe があるところ）を返す。</summary>
    public async Task<string> PrepareAsync(UpdateRelease release, string workDirectory, IProgress<double>? progress, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(workDirectory);

            var expected = release.Sha256;
            if (expected is null && release.ChecksumUrl is { } url)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(UpdateChecker.CheckTimeout);
                expected = UpdateFeedLogic.ParseChecksum(await transport.ReadTextAsync(url, timeout.Token).ConfigureAwait(false), release.AssetName);
            }

            if (expected is null)
            {
                throw new UpdateException("照合値（SHA256）を取得できないため、更新を中止しました。");
            }

            var zip = Path.Combine(workDirectory, release.AssetName);
            await transport.FetchFileAsync(release.DownloadUrl, zip, progress, ct).ConfigureAwait(false);

            string actual;
            await using (var stream = File.OpenRead(zip))
            {
                actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
            }

            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(zip);
                throw new UpdateException("ダウンロードしたファイルの照合値（SHA256）が一致しません。更新を中止しました。");
            }

            var stage = Path.Combine(workDirectory, "stage");
            await Task.Run(() => Extract(zip, stage), ct).ConfigureAwait(false);

            var exe = Path.Combine(stage, UpdateFiles.ExecutableName);
            var built = _readVersion(exe)?.Split('+', 2)[0];
            if (!UpdateVersion.TryParse(built, out var builtVersion)
                || !UpdateVersion.TryParse(release.Version, out var wanted)
                || builtVersion != wanted)
            {
                throw new UpdateException($"配布物の中の版（{built ?? "不明"}）が、知らせた版（{release.Version}）と違います。更新を中止しました。");
            }

            return stage;
        }
        catch (InvalidDataException ex)
        {
            throw new UpdateException("配布物（zip）が壊れています。更新を中止しました。", ex);
        }
        catch (Exception ex) when (UpdateChecker.IsExpected(ex))
        {
            throw new UpdateException(UpdateChecker.Describe(ex), ex);
        }
    }

    /// <summary>zip を展開する。先頭の「Graft/」フォルダは外す。導入先の外やデータを指す名前があれば中止する。</summary>
    internal static void Extract(string zipPath, string destination)
    {
        if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
        Directory.CreateDirectory(destination);

        using var zip = ZipFile.OpenRead(zipPath);
        var files = zip.Entries.Where(e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\')).ToList();
        var names = files.Select(e => e.FullName.Replace('\\', '/')).ToList();
        var prefix = names.Count > 0 && names.All(n => n.StartsWith("Graft/", StringComparison.Ordinal)) ? "Graft/" : "";

        for (var i = 0; i < files.Count; i++)
        {
            var relative = names[i][prefix.Length..];
            if (!InstallManifest.IsSafeRelativePath(relative))
            {
                throw new UpdateException($"配布物に、入れられないファイルが含まれています：{names[i]}");
            }

            var path = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            files[i].ExtractToFile(path, overwrite: false);
        }

        if (!File.Exists(Path.Combine(destination, UpdateFiles.ExecutableName)))
        {
            throw new UpdateException($"配布物に {UpdateFiles.ExecutableName} がありません。更新を中止しました。");
        }
    }
}
