using FluentAssertions;
using Graft.Core.Update;
using Xunit;

namespace Graft.Tests;

/// <summary>更新の確認先の解釈と、版の比較。</summary>
public class UpdateSourceTests
{
    [Theory(DisplayName = "空欄と 1.3.x の既定値は、GitHub の公式リポジトリになる")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("https://api.github.com/repos/Yu5rin/Graft/releases/latest")]
    public void 既定はGitHub(string? text)
        => UpdateSource.Parse(text).Should().Be(UpdateSource.Default);

    [Fact(DisplayName = "github.com のリポジトリの URL と API の URL は GitHub 方式になる")]
    public void GitHubのURL()
    {
        UpdateSource.Parse("https://github.com/a/b/releases").Location.Should().Be("https://github.com/a/b");
        UpdateSource.Parse("https://api.github.com/repos/a/b/releases/latest")
            .Should().Be(new UpdateSource(UpdateSourceKind.GitHub, "https://github.com/a/b"));
    }

    [Fact(DisplayName = "https の URL は latest.json を指す（フォルダなら補う。クエリは保つ）")]
    public void latestJsonのURL()
    {
        UpdateSource.Parse("https://intra.example/graft/latest.json").Location.Should().Be("https://intra.example/graft/latest.json");
        UpdateSource.Parse("https://intra.example/graft").Location.Should().Be("https://intra.example/graft/latest.json");
        UpdateSource.Parse("https://intra.example/x/latest.json?t=1").Location.Should().EndWith("latest.json?t=1");
    }

    [Theory(DisplayName = "http・file・相対パスは断る")]
    [InlineData("http://intra.example/graft")]
    [InlineData("file:///tmp/x")]
    [InlineData("ftp://x/y")]
    [InlineData("updates")]
    [InlineData(@"..\updates")]
    [InlineData(@"C:updates")]
    public void 断る指定(string text)
        => FluentActions.Invoking(() => UpdateSource.Parse(text)).Should().Throw<FormatException>();

    [Theory(DisplayName = "完全なフォルダのパスは共有フォルダ方式になる")]
    [InlineData(@"\\server\share\Graft")]
    [InlineData(@"C:\Graft\updates")]
    public void フォルダ(string text)
        => UpdateSource.Parse(text).Kind.Should().Be(UpdateSourceKind.Folder);

    [Fact(DisplayName = "版は数値で比べ、試験版は解釈しない")]
    public void 版の比較()
    {
        UpdateVersion.TryParse("1.10.0", out var a).Should().BeTrue();
        UpdateVersion.TryParse("v1.9.0", out var b).Should().BeTrue();
        (a > b).Should().BeTrue();
        UpdateVersion.TryParse("2.0.0-beta", out _).Should().BeFalse();
    }
}
