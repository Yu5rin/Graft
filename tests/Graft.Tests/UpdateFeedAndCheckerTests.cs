using System.Net;
using System.Net.Http;
using FluentAssertions;
using Graft.Core.Update;
using Graft.Tests.TestSupport;
using Xunit;

namespace Graft.Tests;

/// <summary>Atom・latest.json・照合値ファイル・管理者の設定・確認の結果。通信は差し替える。</summary>
public class UpdateFeedAndCheckerTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string Atom(params string[] tags)
        => "<?xml version=\"1.0\"?><feed xmlns=\"http://www.w3.org/2005/Atom\">"
            + string.Concat(tags.Select(t => $"<entry><link href=\"https://github.com/Yu5rin/Graft/releases/tag/{t}\"/></entry>"))
            + "</feed>";

    [Fact(DisplayName = "Atom は並び順に頼らず、正式版の最大を選ぶ")]
    public void Atomの最大版()
        => UpdateFeedLogic.LatestFromAtom(Atom("v1.9.0", "v2.0.0-beta", "v1.10.0", "v1.2.0"))!.Value.Tag.Should().Be("v1.10.0");

    [Theory(DisplayName = "Atom でない応答は失敗にする（最新ですと取り違えない）")]
    [InlineData("<html><body>サインインしてください</body></html>")]
    [InlineData("<!DOCTYPE html><p>")]
    [InlineData("")]
    public void Atomでない応答(string body)
        => FluentActions.Invoking(() => UpdateFeedLogic.LatestFromAtom(body)).Should().Throw<FormatException>();

    [Fact(DisplayName = "GitHub の配布物と照合値の URL は規則で組み立てる（旧版と同じ名前）")]
    public void GitHubのURLの組み立て()
    {
        UpdateVersion.TryParse("v1.4.0", out var v);
        var release = UpdateFeedLogic.ForGitHub(UpdateSource.Default, "v1.4.0", v);
        release.DownloadUrl.Should().Be("https://github.com/Yu5rin/Graft/releases/download/v1.4.0/Graft-1.4.0-win-x64.zip");
        release.ChecksumUrl.Should().Be(release.DownloadUrl + ".sha256");
    }

    [Fact(DisplayName = "照合値ファイルは sha256sum の書式。別の名前の行は使わない")]
    public void 照合値()
    {
        UpdateFeedLogic.ParseChecksum($"\uFEFF{Hash}  a.zip\r\n", "a.zip").Should().Be(Hash);
        UpdateFeedLogic.ParseChecksum($"{Hash} *a.zip", "a.zip").Should().Be(Hash);
        UpdateFeedLogic.ParseChecksum($"{Hash}  b.zip", "a.zip").Should().BeNull();
        UpdateFeedLogic.ParseChecksum("<html>", "a.zip").Should().BeNull();
    }

    [Fact(DisplayName = "latest.json を読み、配布物は同じ場所のファイル名だけを受け付ける")]
    public void latestJson()
    {
        var web = UpdateSource.Parse("https://intra.example/g/latest.json");
        var ok = UpdateFeedLogic.ForManifest(web, $"{{\"version\":\"1.4.0\",\"file\":\"g.zip\",\"sha256\":\"{Hash}\",\"notes\":\"直し\"}}");
        ok.DownloadUrl.Should().Be("https://intra.example/g/g.zip");
        ok.Notes.Should().Be("直し");

        foreach (var file in new[] { "../g.zip", "sub/g.zip", @"sub\\g.zip", "https://evil.example/g.zip", "C:g.zip" })
        {
            var json = $"{{\"version\":\"1.4.0\",\"file\":\"{file}\",\"sha256\":\"{Hash}\"}}";
            FluentActions.Invoking(() => UpdateFeedLogic.ForManifest(web, json)).Should().Throw<FormatException>(file);
        }

        FluentActions.Invoking(() => UpdateFeedLogic.ForManifest(web, "{\"version\":\"1.4.0\"}")).Should().Throw<FormatException>("照合値は必須");
    }

    [Fact(DisplayName = "管理者の設定は読み、壊れていたら更新を止める")]
    public void 管理者の設定()
    {
        using var ws = new TempWorkspace();
        UpdatePolicyFile.Load(ws.RootPath).Should().BeNull();

        ws.WriteText(UpdatePolicyFile.FileName, "{ // 社内\n \"source\": \"\\\\\\\\fs\\\\g\", \"checkOnStartup\": false, }");
        var policy = UpdatePolicyFile.Load(ws.RootPath)!;
        policy.Source.Should().Be(@"\\fs\g");
        policy.CheckOnStartup.Should().BeFalse();
        policy.Disabled.Should().BeFalse();

        foreach (var broken in new[] { "{", "[]", "{\"disabled\":\"yes\"}", "{\"source\":1}" })
        {
            ws.WriteText(UpdatePolicyFile.FileName, broken);
            UpdatePolicyFile.Load(ws.RootPath)!.Disabled.Should().BeTrue(broken);
        }
    }

    [Fact(DisplayName = "GitHub では照合値ファイルがそろうまで「準備中」、そろえば「新しい版」、同じ版は「最新」")]
    public async Task 確認の結果()
    {
        var transport = new FakeUpdateTransport { [UpdateSource.Default.AtomUrl] = Atom("v1.4.0") };
        var checker = new UpdateChecker(transport);

        (await checker.CheckAsync(UpdateSource.Default, "1.3.10")).Status.Should().Be(UpdateCheckStatus.Preparing);

        var url = "https://github.com/Yu5rin/Graft/releases/download/v1.4.0/Graft-1.4.0-win-x64.zip.sha256";
        transport[url] = $"{Hash}  Graft-1.4.0-win-x64.zip\n";
        var available = await checker.CheckAsync(UpdateSource.Default, "1.3.10");
        available.Status.Should().Be(UpdateCheckStatus.Available);
        available.Release!.Sha256.Should().Be(Hash);

        (await checker.CheckAsync(UpdateSource.Default, "1.4.0")).Status.Should().Be(UpdateCheckStatus.UpToDate);
        (await checker.CheckAsync(UpdateSource.Default, "2.0.0")).Status.Should().Be(UpdateCheckStatus.UpToDate);
    }

    [Fact(DisplayName = "通信の失敗や認証ページは、理由つきの失敗になる")]
    public async Task 確認の失敗()
    {
        var html = new FakeUpdateTransport { [UpdateSource.Default.AtomUrl] = "<html/>" };
        (await new UpdateChecker(html).CheckAsync(UpdateSource.Default, "1.0.0")).Status.Should().Be(UpdateCheckStatus.Error);

        var proxy = new FakeUpdateTransport { Failure = new HttpRequestException("x", null, HttpStatusCode.ProxyAuthenticationRequired) };
        (await new UpdateChecker(proxy).CheckAsync(UpdateSource.Default, "1.0.0")).Error.Should().Contain("プロキシ");
    }

    [Fact(DisplayName = "確認先が共有フォルダなら latest.json を読み、配布物はそのフォルダの中")]
    public async Task 共有フォルダの確認()
    {
        using var ws = new TempWorkspace();
        ws.WriteText("latest.json", $"{{\"version\":\"9.0.0\",\"file\":\"g.zip\",\"sha256\":\"{Hash}\"}}");
        var result = await new UpdateChecker(new UpdateTransport()).CheckAsync(new UpdateSource(UpdateSourceKind.Folder, ws.RootPath), "1.0.0");
        result.Status.Should().Be(UpdateCheckStatus.Available, result.Error);
        result.Release!.DownloadUrl.Should().Be(Path.Combine(ws.RootPath, "g.zip"));
    }
}
