using System.Text.RegularExpressions;
using FluentAssertions;
using Graft.Core.Update;
using Xunit;

namespace Graft.Tests;

/// <summary>配る側（release.yml と導入スクリプト）が、読む側の約束から外れていないこと。</summary>
public class ReleasePackagingTests
{
    private static string Read(string relative)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Graft.sln"))) directory = directory.Parent;
        directory.Should().NotBeNull();
        return File.ReadAllText(Path.Combine(directory!.FullName, relative));
    }

    [Fact(DisplayName = "release.yml は zip・照合値・latest.json・導入と削除のスクリプトを毎回添付する")]
    public void 添付()
    {
        var yml = Read(".github/workflows/release.yml");
        var version = "${{ steps.ver.outputs.version }}";
        foreach (var file in new[]
                 {
                     UpdateSource.AssetFileName(version), UpdateSource.AssetFileName(version) + ".sha256",
                     UpdateSource.ManifestFileName, "tools/Install-Graft.ps1", "tools/Uninstall-Graft.ps1",
                 })
        {
            yml.Should().MatchRegex(@"(?m)^\s+" + Regex.Escape(file) + @"\s*$");
        }
    }

    [Fact(DisplayName = "zip の中身は6ファイルのまま（1.3.x の更新処理が受け付ける形）")]
    public void 中身()
    {
        var yml = Read(".github/workflows/release.yml");
        UpdateFiles.RequiredFileNames.Should().HaveCount(6);
        foreach (var name in UpdateFiles.RequiredFileNames) yml.Should().Contain($"'{name}'");
    }

    [Theory(DisplayName = "導入と削除のスクリプトは、アプリと同じ名前を使い、BOM 付き（PowerShell 5.1 向け）")]
    [InlineData("tools/Install-Graft.ps1")]
    [InlineData("tools/Uninstall-Graft.ps1")]
    public void スクリプトの名前(string script)
    {
        var text = Read(script);
        foreach (var name in new[] { UpdateFiles.ManifestFileName, UpdateFiles.MarkerFileName, UpdateFiles.BackupDirectoryName })
        {
            text.Should().Contain(name);
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "Graft.sln"))) directory = directory.Parent;
        File.ReadAllBytes(Path.Combine(directory.FullName, script)).Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
    }
}
