using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Graft.Infra;
using Graft.Platform;
using Graft.UiTests.TestSupport;
using Graft.ViewModels;
using Graft.Views;
using Xunit;

namespace Graft.UiTests;

/// <summary>
/// 設定全体を置き換える操作（既定に戻す・JSON の保存）が実行中のアプリへ反映されることと、
/// ホットキーの欄を操作している間だけ OS 全体の登録を外すことを確かめる。
/// </summary>
public sealed class SettingsReflectTests
{
    private static async Task<(SettingsViewModel ViewModel, ScriptedDialogs Dialogs, List<Settings> Applied)> CreateAsync()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "graft-reflect-" + Guid.NewGuid().ToString("N")));
        paths.EnsureCoreDirectoriesExist();
        var dialogs = new ScriptedDialogs();
        var applied = new List<Settings>();
        var viewModel = new SettingsViewModel(paths, dialogs, new AvaloniaUiServices(), applied.Add);
        await viewModel.InitializeAsync();
        return (viewModel, dialogs, applied);
    }

    private static async Task WaitAsync()
    {
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(40);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task 既定に戻すと_実行中のアプリにも反映する()
    {
        var (viewModel, _, applied) = await CreateAsync();
        viewModel.ClipboardWatchEnabled = true;
        await viewModel.FlushPendingSaveAsync();
        applied.Clear();

        viewModel.ResetToDefaultsCommand.Execute(null);
        await WaitAsync();

        var reflected = Assert.Single(applied);
        Assert.False(reflected.ClipboardWatch.Enabled);
    }

    [AvaloniaFact]
    public async Task JSONの保存も_実行中のアプリに反映する()
    {
        var (viewModel, _, applied) = await CreateAsync();
        viewModel.JsonText = viewModel.JsonText.Replace("\"Ctrl+Alt+V\"", "\"Ctrl+Alt+B\"");

        viewModel.SaveJsonCommand.Execute(null);
        await WaitAsync();

        Assert.Equal("Ctrl+Alt+B", Assert.Single(applied).Hotkey);
    }

    [AvaloniaFact]
    public async Task ホットキーの欄にいる間だけ_登録を外す()
    {
        var (viewModel, _, _) = await CreateAsync();
        var calls = new List<bool>();
        viewModel.HotkeySuspender = calls.Add;
        var window = new SettingsWindow(viewModel);
        window.Show();
        await WaitAsync();

        var boxes = window.GetVisualDescendants().OfType<TextBox>()
            .Where(HotkeyCaptureBehavior.GetIsEnabled).ToList();
        Assert.Equal(2, boxes.Count);

        boxes[0].Focus();
        await WaitAsync();
        Assert.True(calls.Count > 0 && calls[^1]);

        window.GetVisualDescendants().OfType<TabControl>().First().Focus();
        window.GetVisualDescendants().OfType<TabItem>().First().Focus();
        await WaitAsync();
        Assert.False(calls[^1]);

        window.Close();
        await WaitAsync();
        Assert.False(calls[^1]);
    }
}
