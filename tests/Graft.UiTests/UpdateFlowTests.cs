using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using FluentAssertions;
using Graft.Core;
using Graft.Core.Update;
using Graft.Infra;
using Graft.Platform;
using Graft.ViewModels;
using Graft.Views;
using Graft.Features;
using Xunit;

namespace Graft.UiTests;

/// <summary>更新の画面の流れ（起動時・手動・小窓・入れ替えの開始）。通信と「適用する役」の起動は差し替える。</summary>
public sealed class UpdateFlowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "graft-updateflow-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private sealed class Dialogs : IDialogService
    {
        public UpdateOfferChoice Choice { get; set; } = UpdateOfferChoice.Later;
        public List<UpdateOffer> Offers { get; } = new();
        public List<string> Messages { get; } = new();
        public int ProgressOpened { get; private set; }
        public int ProgressClosed { get; private set; }

        public Task<UpdateOfferChoice> ShowUpdateOfferAsync(UpdateOffer offer)
        {
            Offers.Add(offer);
            return Task.FromResult(Choice);
        }

        public IUpdateProgressDialog ShowUpdateProgress(string message)
        {
            ProgressOpened++;
            return new Progress(this);
        }

        private sealed class Progress(Dialogs owner) : IUpdateProgressDialog
        {
            public void Report(double fraction) { }
            public void Dispose() => owner.ProgressClosed++;
        }

        public Task ShowMessageAsync(string title, string message) { Messages.Add(message); return Task.CompletedTask; }
        public Task<bool> ConfirmAsync(string title, string message, string actionLabel) => Task.FromResult(false);
        public Task<bool?> ConfirmThreeWayAsync(string title, string message, string yesLabel, string noLabel) => Task.FromResult((bool?)null);
        public Task<string?> PromptAsync(string title, string message, string? initial = null) => Task.FromResult((string?)null);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult((string?)null);
        public Task<string?> PickFileAsync(string title, IReadOnlyList<string>? extensions = null) => Task.FromResult((string?)null);
        public Task<string?> SaveFileAsync(string title, string suggestedFileName, IReadOnlyList<string>? extensions = null) => Task.FromResult((string?)null);
    }

    private sealed class Transport : IUpdateTransport
    {
        public int Requests { get; private set; }
        public Dictionary<string, string> Texts { get; } = new();
        public byte[]? File { get; set; }

        public Task<string> ReadTextAsync(string location, CancellationToken ct)
        {
            Requests++;
            return Texts.TryGetValue(location, out var t)
                ? Task.FromResult(t)
                : Task.FromException<string>(new HttpRequestException("404", null, HttpStatusCode.NotFound));
        }

        public Task FetchFileAsync(string location, string destination, IProgress<double>? progress, CancellationToken ct)
        {
            Requests++;
            return System.IO.File.WriteAllBytesAsync(destination, File!, ct);
        }
    }

    private const string Feed = "https://intra.example/graft/latest.json";

    private sealed record Harness(SettingsViewModel Vm, Dialogs Dialogs, Transport Transport, List<string> Launched)
    {
        public int Exits { get; set; }
        public UpdateNotice? Notice { get; set; }
        public string? Banner { get; set; }
    }

    private async Task<Harness> CreateAsync(string version = "99.0.0", string? policy = null, string? sha = null)
    {
        var exeDir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(exeDir);
        if (policy is not null) File.WriteAllText(Path.Combine(exeDir, UpdatePolicyFile.FileName), policy);
        var appPaths = new AppPaths(exeDir);
        appPaths.EnsureCoreDirectoriesExist();

        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("Graft/Graft.exe").Open()))
        {
            writer.Write("new");
        }

        var bytes = memory.ToArray();
        var transport = new Transport { File = bytes };
        transport.Texts[Feed] = $"{{\"version\":\"{version}\",\"file\":\"g.zip\",\"sha256\":\"{sha ?? Convert.ToHexString(SHA256.HashData(bytes))}\",\"notes\":\"直しました\"}}";

        var dialogs = new Dialogs();
        var vm = new SettingsViewModel(appPaths, dialogs, new AvaloniaUiServices(), exeDirectory: exeDir, updateTransport: transport);
        await vm.InitializeAsync();
        vm.UpdateCheckUrl = Feed;
        var h = new Harness(vm, dialogs, transport, new List<string>());
        vm.InstallDirectoryResolver = () => exeDir;
        vm.CannotInstallReason = _ => null;
        vm.ReadExecutableVersion = _ => version;
        vm.LaunchApplyAsync = (stage, target, from) => { h.Launched.Add(stage); return Task.CompletedTask; };
        vm.ExitForUpdateRequested += (_, _) => h.Exits++;
        vm.UpdateNoticeChanged += (_, n) => h.Notice = n;
        vm.AvailableUpdateChanged += (_, v) => h.Banner = v;
        return h;
    }

    private static async Task CheckNowAsync(Harness h)
    {
        h.Vm.CheckForUpdateNowCommand.Execute(null);
        for (var i = 0; i < 500 && (h.Vm.IsUpdateBusy || h.Notice?.Text == "更新を確認しています…"); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }

    [AvaloniaFact(DisplayName = "起動時の確認は小窓を出さず、帯のボタンだけを出す")]
    public async Task 起動時は帯だけ()
    {
        var h = await CreateAsync();

        await h.Vm.CheckForUpdateOnStartupAsync(isRestartLaunch: false);

        h.Banner.Should().Be("99.0.0");
        h.Dialogs.Offers.Should().BeEmpty();
        h.Notice.Should().BeNull();
    }

    [AvaloniaFact(DisplayName = "起動時の確認の失敗は画面に出さない")]
    public async Task 起動時の失敗は黙る()
    {
        var h = await CreateAsync();
        h.Transport.Texts.Clear();

        await h.Vm.CheckForUpdateOnStartupAsync(isRestartLaunch: false);

        h.Banner.Should().BeNull();
        h.Notice.Should().BeNull();
        h.Dialogs.Messages.Should().BeEmpty();
    }

    [AvaloniaFact(DisplayName = "自己再起動・更新直後・テスト用の起動・設定オフでは通信しない")]
    public async Task 通信しない起動()
    {
        var h = await CreateAsync();
        await h.Vm.CheckForUpdateOnStartupAsync(isRestartLaunch: true);
        await h.Vm.CheckForUpdateOnStartupAsync(isRestartLaunch: false, isSpecialLaunch: true);
        await h.Vm.CheckForUpdateOnStartupAsync(isRestartLaunch: true, updatedFrom: "1.0.0");
        h.Vm.UpdateCheckOnStartup = false;
        await h.Vm.CheckForUpdateOnStartupAsync(isRestartLaunch: false);

        h.Transport.Requests.Should().Be(0);
        h.Notice!.Text.Should().Be($"Graft を 1.0.0 から {h.Vm.CurrentVersionText} に更新しました");
    }

    [AvaloniaFact(DisplayName = "手動の確認: 最新・失敗は知らせ、失敗は理由つきで残る")]
    public async Task 手動の結果()
    {
        var latest = await CreateAsync(version: "0.0.1");
        await CheckNowAsync(latest);
        latest.Notice!.Text.Should().Be($"最新の版です（{latest.Vm.CurrentVersionText}）");

        var failing = await CreateAsync();
        failing.Transport.Texts.Clear();
        await CheckNowAsync(failing);
        failing.Notice!.IsError.Should().BeTrue();
        failing.Notice.Text.Should().StartWith("更新を確認できませんでした：");
    }

    [AvaloniaFact(DisplayName = "小窓で「あとで」なら何もしない。内容に版と更新内容が入る")]
    public async Task あとで()
    {
        var h = await CreateAsync();
        await CheckNowAsync(h);

        var offer = h.Dialogs.Offers.Should().ContainSingle().Subject;
        offer.NewVersion.Should().Be("99.0.0");
        offer.Notes.Should().Be("直しました");
        h.Dialogs.ProgressOpened.Should().Be(0);
        h.Launched.Should().BeEmpty();
    }

    [AvaloniaFact(DisplayName = "「今すぐ更新」は照合して適用する役を起動し、終了を求める")]
    public async Task 今すぐ更新()
    {
        var h = await CreateAsync();
        h.Dialogs.Choice = UpdateOfferChoice.Install;

        await CheckNowAsync(h);

        h.Dialogs.Messages.Should().BeEmpty();
        h.Launched.Should().ContainSingle();
        h.Exits.Should().Be(1);
        h.Dialogs.ProgressClosed.Should().Be(1);
        h.Vm.IsInstallingUpdate.Should().BeFalse();
    }

    [AvaloniaFact(DisplayName = "設定画面を開いたままの更新でも、本体の画面まで閉じる")]
    public async Task 設定画面を開いたまま終了する()
    {
        // 手動の確認の入口は設定画面の中にある。子の画面が「閉じる」を取り消すと本体も閉じず、
        // 適用する役が待ち切れずに中止していた（未保存の確認も外れたままになっていた）。
        var h = await CreateAsync();
        var appPaths = new AppPaths(Path.Combine(_root, Guid.NewGuid().ToString("N")));
        appPaths.EnsureCoreDirectoriesExist();
        var shell = StartupCoordinator.BuildShellViewModel(
            appPaths, new Settings(), new SettingsStore(appPaths), new PatchQueue(appPaths), new ProjectStore(appPaths),
            new RevisionStore(appPaths), new RevisionRestorer(appPaths), h.Dialogs, new AvaloniaUiServices(), openSettings: () => { });
        var main = new ShellWindow(shell) { Width = 1280, Height = 800 };
        var mainClosed = false;
        main.Closed += (_, _) => mainClosed = true;
        main.Show();
        var settings = new SettingsWindow(h.Vm);
        var settingsClosed = false;
        settings.Closed += (_, _) => settingsClosed = true;
        _ = settings.ShowDialog(main);
        Dispatcher.UIThread.RunJobs();

        main.CloseForUpdate();

        settingsClosed.Should().BeTrue();
        mainClosed.Should().BeTrue();
    }

    [AvaloniaFact(DisplayName = "照合値が一致しなければ、起動せず理由を知らせて終了しない")]
    public async Task 照合値の不一致()
    {
        var h = await CreateAsync(sha: new string('0', 64));
        h.Dialogs.Choice = UpdateOfferChoice.Install;

        await CheckNowAsync(h);

        h.Launched.Should().BeEmpty();
        h.Exits.Should().Be(0);
        h.Dialogs.Messages.Should().ContainSingle().Which.Should().StartWith("更新できませんでした：").And.Contain("一致しません");
        h.Dialogs.ProgressClosed.Should().Be(1);
    }

    [AvaloniaFact(DisplayName = "保存の確認でキャンセル・処理の実行中はダウンロードを始めない")]
    public async Task 始めない条件()
    {
        var cancelled = await CreateAsync();
        cancelled.Dialogs.Choice = UpdateOfferChoice.Install;
        cancelled.Vm.ConfirmUnsavedDocumentsAsync = () => Task.FromResult(false);
        await CheckNowAsync(cancelled);
        cancelled.Dialogs.ProgressOpened.Should().Be(0);
        cancelled.Exits.Should().Be(0);

        var busy = await CreateAsync();
        busy.Dialogs.Choice = UpdateOfferChoice.Install;
        busy.Vm.UpdateBusyReason = () => "パッチの適用";
        await CheckNowAsync(busy);
        busy.Dialogs.ProgressOpened.Should().Be(0);
        busy.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("パッチの適用");
    }

    [AvaloniaFact(DisplayName = "ダウンロードの間に編集が変わったら中止する")]
    public async Task 編集が変わったら中止()
    {
        var h = await CreateAsync();
        h.Dialogs.Choice = UpdateOfferChoice.Install;
        var calls = 0;
        h.Vm.DocumentStateSnapshot = () => (calls++).ToString();

        await CheckNowAsync(h);

        h.Launched.Should().BeEmpty();
        h.Exits.Should().Be(0);
        h.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("編集内容が変わった");
    }

    [AvaloniaFact(DisplayName = "適用する役が起動できなければ、いまの版のまま続ける")]
    public async Task 起動できない()
    {
        var h = await CreateAsync();
        h.Dialogs.Choice = UpdateOfferChoice.Install;
        h.Vm.LaunchApplyAsync = (_, _, _) => Task.FromException(new UpdateException("起動できませんでした。いまの版のまま続けます。"));

        await CheckNowAsync(h);

        h.Exits.Should().Be(0);
        h.Dialogs.Messages.Should().ContainSingle().Which.Should().Contain("いまの版のまま");
    }

    [AvaloniaFact(DisplayName = "管理者の設定: 止める・確認先と起動時の確認を固定する・壊れていたら止める")]
    public async Task 管理者の設定()
    {
        var stopped = await CreateAsync(policy: "{\"disabled\":true}");
        stopped.Vm.IsUpdateEnabled.Should().BeFalse();
        stopped.Vm.CheckForUpdateNowCommand.CanExecute(null).Should().BeFalse();
        await stopped.Vm.CheckForUpdateOnStartupAsync(isRestartLaunch: false);
        stopped.Transport.Requests.Should().Be(0);

        var broken = await CreateAsync(policy: "{");
        broken.Vm.IsUpdateEnabled.Should().BeFalse();

        var fixedSource = await CreateAsync(policy: "{\"source\":\"https://admin.example/x\",\"checkOnStartup\":false}");
        fixedSource.Vm.IsUpdateSourceEditable.Should().BeFalse();
        fixedSource.Vm.IsUpdateCheckOnStartupEditable.Should().BeFalse();
        fixedSource.Vm.UpdatePolicyNotice.Should().Contain("Graft.update.json");
        await fixedSource.Vm.CheckForUpdateOnStartupAsync(isRestartLaunch: false);
        fixedSource.Transport.Requests.Should().Be(0);
    }

    [AvaloniaFact(DisplayName = "確認先の誤りはその場に出し、保存しない")]
    public async Task 確認先の誤り()
    {
        var h = await CreateAsync();

        h.Vm.UpdateCheckUrl = "http://intra.example/x";

        h.Vm.UpdateSourceError.Should().Contain("https");
        await Task.Delay(300);
        Dispatcher.UIThread.RunJobs();
        var saved = await new SettingsStore(new AppPaths(h.Vm.InstallDirectoryResolver()!)).LoadAsync();
        saved.Value.Update.CheckUrl.Should().NotStartWith("http://");
    }

    [AvaloniaFact(DisplayName = "小窓のボタンは「今すぐ更新・あとで・配布元を開く」。入れ替えられなければ「配布元を開く・あとで」")]
    public async Task 小窓のボタン()
    {
        IReadOnlyList<string>? labels = null;
        var service = new AvaloniaDialogService();
        AvaloniaDialogService.OnButtonRowBuiltForTests = (window, buttons) =>
        {
            labels = buttons.Select(b => (string)b.Content!).ToList();
            Dispatcher.UIThread.Post(window.Close);
        };
        try
        {
            (await service.ShowUpdateOfferAsync(new UpdateOffer("1.0.0", "2.0.0", null, null))).Should().Be(UpdateOfferChoice.Later);
            labels.Should().Equal("今すぐ更新", "あとで", "配布元を開く");
            (await service.ShowUpdateOfferAsync(new UpdateOffer("1.0.0", "2.0.0", null, "理由"))).Should().Be(UpdateOfferChoice.Later);
            labels.Should().Equal("配布元を開く", "あとで");
        }
        finally
        {
            AvaloniaDialogService.OnButtonRowBuiltForTests = null;
        }
    }
}
