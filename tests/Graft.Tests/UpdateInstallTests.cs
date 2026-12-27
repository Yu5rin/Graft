using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Graft.Core.Update;
using Graft.Tests.TestSupport;
using Xunit;

namespace Graft.Tests;

/// <summary>配布物の取得・照合・展開と、導入先の入れ替え・復元。</summary>
public class UpdateInstallTests
{
    private static void Put(string directory, string relative, string text)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string Read(string directory, string relative) => File.ReadAllText(Path.Combine(directory, relative));

    /// <summary>旧版の導入先（一覧つき、利用者のファイルとデータつき）と、新版の展開先。</summary>
    private static (string Target, string Stage) Prepare(TempWorkspace ws)
    {
        var target = ws.CreateDirectory("app");
        Put(target, "Graft.exe", "old-exe");
        Put(target, "lib.dll", "old-lib");
        Put(target, "gone.txt", "old-only");
        Put(target, "data/settings.json", "{}");
        Put(target, "datapath.txt", "x");
        Put(target, "mine.txt", "利用者のファイル");
        InstallManifest.Write(target, ["Graft.exe", "lib.dll", "gone.txt"]);

        var stage = ws.CreateDirectory("work/stage");
        Put(stage, "Graft.exe", "new-exe");
        Put(stage, "lib.dll", "new-lib");
        Put(stage, "added.txt", "new-only");
        return (target, stage);
    }

    private static void ShouldBeOld(string target)
    {
        Read(target, "Graft.exe").Should().Be("old-exe");
        Read(target, "lib.dll").Should().Be("old-lib");
        Read(target, "gone.txt").Should().Be("old-only");
        File.Exists(Path.Combine(target, "added.txt")).Should().BeFalse();
        InstallManifest.Read(target).Should().BeEquivalentTo("Graft.exe", "lib.dll", "gone.txt");
    }

    [Fact(DisplayName = "入れ替えは一覧にあるものだけを扱い、利用者のファイルとデータは残す")]
    public void 成功()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        var installer = new FolderInstaller();

        installer.Install(target, stage).Status.Should().Be(InstallStatus.Success);
        FolderInstaller.HasUnfinishedUpdate(target).Should().BeFalse();
        installer.Commit();

        Read(target, "Graft.exe").Should().Be("new-exe");
        Read(target, "added.txt").Should().Be("new-only");
        File.Exists(Path.Combine(target, "gone.txt")).Should().BeFalse();
        Read(target, "mine.txt").Should().Be("利用者のファイル");
        Read(target, "data/settings.json").Should().Be("{}");
        Read(target, "datapath.txt").Should().Be("x");
        InstallManifest.Read(target).Should().BeEquivalentTo("Graft.exe", "lib.dll", "added.txt");
        Directory.Exists(Path.Combine(target, UpdateFiles.BackupDirectoryName)).Should().BeFalse();
    }

    private sealed class Failing(Func<string, bool> failCopy, Func<string, bool>? failMove = null) : InstallFileOperations
    {
        public override void Copy(string source, string destination)
        {
            if (failCopy(destination)) throw new IOException("わざと失敗");
            base.Copy(source, destination);
        }

        public override void Move(string source, string destination)
        {
            if (failMove?.Invoke(destination) == true) throw new IOException("わざと失敗");
            base.Move(source, destination);
        }
    }

    [Theory(DisplayName = "途中で失敗したら全部戻し、目印と退避は残さない")]
    [InlineData("Graft.exe")]
    [InlineData("lib.dll")]
    [InlineData("added.txt")]
    public void 写しの失敗(string name)
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);

        var result = new FolderInstaller(new Failing(d => Path.GetFileName(d) == name)).Install(target, stage);

        result.Status.Should().Be(InstallStatus.RolledBack, result.Message);
        ShouldBeOld(target);
        FolderInstaller.HasUnfinishedUpdate(target).Should().BeFalse();
        Directory.Exists(Path.Combine(target, UpdateFiles.BackupDirectoryName)).Should().BeFalse();
    }

    [Fact(DisplayName = "戻せなかったら目印と退避を残し、次の入れ替えは断る")]
    public void 復元の失敗()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        var backup = UpdateFiles.BackupDirectoryName;

        // 写しに失敗し、さらに Graft.exe を戻す移動も失敗させる。
        var operations = new Failing(d => Path.GetFileName(d) == "added.txt",
            d => Path.GetFileName(d) == "Graft.exe" && !d.Contains(backup));
        var result = new FolderInstaller(operations).Install(target, stage);

        result.Status.Should().Be(InstallStatus.Broken);
        FolderInstaller.HasUnfinishedUpdate(target).Should().BeTrue();
        Read(target, $"{backup}/Graft.exe").Should().Be("old-exe", "退避は消さない");
        new FolderInstaller().Install(target, stage).Status.Should().Be(InstallStatus.Refused);
        Read(target, $"{backup}/Graft.exe").Should().Be("old-exe");
    }

    [Fact(DisplayName = "入れ替えたあとの取りやめ（新版が起動できない）は元へ戻す")]
    public void 取りやめ()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        var installer = new FolderInstaller();
        installer.Install(target, stage);

        installer.Rollback().Status.Should().Be(InstallStatus.RolledBack);
        ShouldBeOld(target);
    }

    [Fact(DisplayName = "一覧が無い場所は入れ替えない")]
    public void 一覧が無い()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        File.Delete(Path.Combine(target, UpdateFiles.ManifestFileName));

        new FolderInstaller().Install(target, stage).Status.Should().Be(InstallStatus.Refused);
        Read(target, "Graft.exe").Should().Be("old-exe");
    }

    [Theory(DisplayName = "導入先の外やデータを指す名前は受け付けない")]
    [InlineData("../x", false)]
    [InlineData("a/../../x", false)]
    [InlineData("/etc/x", false)]
    [InlineData("C:/x", false)]
    [InlineData("data/settings.json", false)]
    [InlineData("DATA/x", false)]
    [InlineData("data./x", false)]
    [InlineData("datapath.txt", false)]
    [InlineData("Graft.update.json", false)]
    [InlineData("graft-files.txt", false)]
    [InlineData("Graft.exe", true)]
    [InlineData("docs/取扱説明書.md", true)]
    public void 相対パス(string path, bool ok) => InstallManifest.IsSafeRelativePath(path).Should().Be(ok);

    private static (UpdateRelease Release, IUpdateTransport Transport) Publish(
        TempWorkspace ws, Action<ZipArchive> build, string version = "2.0.0", string? sha = null)
    {
        var folder = ws.CreateDirectory("feed");
        var zip = Path.Combine(folder, UpdateSource.AssetFileName(version));
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) build(archive);
        sha ??= Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip))).ToLowerInvariant();
        return (new UpdateRelease(version, zip, sha, null, null, folder), new UpdateTransport());
    }

    private static void Entry(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), Encoding.UTF8);
        writer.Write(text);
    }

    [Fact(DisplayName = "照合して展開し、Graft/ の下を取り出す")]
    public async Task 展開()
    {
        using var ws = new TempWorkspace();
        var (release, transport) = Publish(ws, a => { Entry(a, "Graft/Graft.exe", "new"); Entry(a, "Graft/lib.dll", "l"); });

        var stage = await new UpdatePackage(transport, _ => "2.0.0+abc").PrepareAsync(release, ws.Combine("work"), null, default);

        File.Exists(Path.Combine(stage, "Graft.exe")).Should().BeTrue();
        File.Exists(Path.Combine(stage, "lib.dll")).Should().BeTrue();
    }

    [Theory(DisplayName = "照合値の不一致・版の違い・外を指す名前・壊れた zip・exe なしは中止する")]
    [InlineData("sha")]
    [InlineData("version")]
    [InlineData("slip")]
    [InlineData("data")]
    [InlineData("noexe")]
    public async Task 中止(string kind)
    {
        using var ws = new TempWorkspace();
        var (release, transport) = Publish(ws, a =>
        {
            if (kind != "noexe") Entry(a, "Graft/Graft.exe", "new");
            if (kind == "slip") Entry(a, "Graft/../../evil.txt", "x");
            if (kind == "data") Entry(a, "Graft/data/settings.json", "x");
            Entry(a, "Graft/lib.dll", "l");
        }, sha: kind == "sha" ? new string('0', 64) : null);

        var package = new UpdatePackage(transport, _ => kind == "version" ? "1.0.0" : "2.0.0");

        await FluentActions.Awaiting(() => package.PrepareAsync(release, ws.Combine("work"), null, default))
            .Should().ThrowAsync<UpdateException>();
        File.Exists(ws.Combine("evil.txt")).Should().BeFalse();
    }

    private sealed class FakeHost : IApplyHost
    {
        public List<string> Events { get; } = new();
        public bool LockAvailable { get; init; } = true;
        public bool ParentExits { get; init; } = true;
        public List<string> Others { get; init; } = new();
        public Func<IReadOnlyList<string>, bool> StartFails { get; init; } = _ => false;
        public bool Locked { get; private set; }

        public IDisposable? TryAcquireUpdateLock(string target)
        {
            if (!LockAvailable) return null;
            Locked = true;
            Events.Add("lock");
            return new Releaser(this);
        }

        private sealed class Releaser(FakeHost host) : IDisposable
        {
            public void Dispose()
            {
                if (!host.Locked) return;
                host.Locked = false;
                host.Events.Add("unlock");
            }
        }

        public void SignalReady(string eventName) => Events.Add("ready");
        public bool WaitForExit(int processId, TimeSpan timeout) { Events.Add("wait"); return ParentExits; }
        public IReadOnlyList<string> OtherProcessesIn(string target) => Others;

        public void Start(string executable, IReadOnlyList<string> arguments)
        {
            Locked.Should().BeFalse("起動し直す前に錠を手放す");
            Events.Add("start " + string.Join(' ', arguments));
            if (StartFails(arguments)) throw new InvalidOperationException("起動できない");
        }

        public void Notify(string message) => Events.Add("notify");
        public void Log(string message) { }
    }

    private static ApplyArguments Args(string target) => new(target, 123, "1.0.0", "ev");

    [Fact(DisplayName = "適用する役: 錠 → 合図 → 旧版の終了待ち → 入れ替え → 錠を手放して新版を起動")]
    public void 適用の成功()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        var host = new FakeHost();

        ApplyRole.Run(Args(target), stage, host).Should().Be(0);

        host.Events.Should().Equal("lock", "ready", "wait", "unlock", "start --updated-from 1.0.0 --graft-restarted");
        Read(target, "Graft.exe").Should().Be("new-exe");
        Directory.Exists(Path.Combine(target, UpdateFiles.BackupDirectoryName)).Should().BeFalse();
    }

    [Fact(DisplayName = "適用する役: 合図の前の失敗は理由を書き残して終える（旧版はまだ動いている）")]
    public void 合図の前の失敗()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        var host = new FakeHost { LockAvailable = false };

        ApplyRole.Run(Args(target), stage, host).Should().Be(1);

        host.Events.Should().BeEmpty();
        File.ReadAllText(Path.Combine(ws.Combine("work"), ApplyRole.ErrorFileName)).Should().Contain("別の更新");
    }

    [Fact(DisplayName = "適用する役: 旧版が終わらなければ知らせて終える（二重に起動しない）")]
    public void 旧版が終わらない()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        var host = new FakeHost { ParentExits = false };

        ApplyRole.Run(Args(target), stage, host).Should().Be(1);

        host.Events.Should().Equal("lock", "ready", "wait", "notify", "unlock");
        ShouldBeOld(target);
    }

    [Fact(DisplayName = "適用する役: ほかのプロセスがあれば入れ替えず、知らせてから旧版を起動し直す")]
    public void 他のプロセス()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        var host = new FakeHost { Others = ["Graft（1）"] };

        ApplyRole.Run(Args(target), stage, host).Should().Be(1);

        host.Events.Should().Equal("lock", "ready", "wait", "notify", "unlock", "start --graft-restarted");
        ShouldBeOld(target);
    }

    [Fact(DisplayName = "適用する役: 入れ替えに失敗しても、知らせてから旧版を起動し直す")]
    public void 入れ替えの失敗()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        var host = new FakeHost();

        ApplyRole.Run(Args(target), stage, host, new FolderInstaller(new Failing(d => d.EndsWith("lib.dll", StringComparison.Ordinal))))
            .Should().Be(1);

        host.Events.Should().Equal("lock", "ready", "wait", "notify", "unlock", "start --graft-restarted");
        ShouldBeOld(target);
    }

    [Fact(DisplayName = "適用する役: 新版が起動できなければ元へ戻して旧版を起動する")]
    public void 新版が起動できない()
    {
        using var ws = new TempWorkspace();
        var (target, stage) = Prepare(ws);
        var host = new FakeHost { StartFails = a => a[0] == ApplyArguments.UpdatedFromSwitch };

        ApplyRole.Run(Args(target), stage, host).Should().Be(1);

        host.Events.Last().Should().Be("start --graft-restarted");
        host.Events.Should().Contain("notify");
        ShouldBeOld(target);
    }

    [Fact(DisplayName = "更新用の引数は往復できる（配った版との約束）")]
    public void 引数()
    {
        var args = new ApplyArguments(@"C:\app dir", 42, "1.3.10", @"Local\x", @"C:\log dir\update.log");
        ApplyArguments.Parse(args.ToArgumentList()).Should().Be(args);
        args.ToArgumentList()[0].Should().Be("--apply-update");
    }

    [Fact(DisplayName = "データが届かなくなったら打ち切り、書きかけは残さない")]
    public async Task 無通信の打ち切り()
    {
        using var ws = new TempWorkspace();
        using var client = new System.Net.Http.HttpClient(new StallingHandler());
        var transport = new UpdateTransport(client, TimeSpan.FromMilliseconds(200));
        var destination = ws.Combine("a.zip");

        await FluentActions.Awaiting(() => transport.FetchFileAsync("https://example.invalid/a.zip", destination, null, default))
            .Should().ThrowAsync<TimeoutException>();
        File.Exists(destination).Should().BeFalse();
    }

    private sealed class StallingHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new System.Net.Http.HttpResponseMessage { Content = new System.Net.Http.StreamContent(new StallingStream()) });
    }

    private sealed class StallingStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }
}
