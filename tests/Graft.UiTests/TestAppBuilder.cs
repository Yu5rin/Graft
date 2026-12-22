using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

[assembly: AvaloniaTestApplication(typeof(Graft.UiTests.TestAppBuilder))]

namespace Graft.UiTests;

/// <summary>
/// headless UIテストのアプリ構築（仕様書v2.1 18章・附録A.7）。
/// UseHeadlessDrawing=false とすることで Skia が実際に描画し、
/// CaptureRenderedFrame で画面を画像として取得できる。画面のない環境で完結する。
///
/// AfterSetup で同期の仕組みを付け直すのは、テストが不定期に止まるのを防ぐため。
/// Avalonia.Headless（11.2.3）は、テストの終了時にフォントなどの部品を外してから、残っていた
/// 画面の処理を実行する。そこで例外が起きると片づけが打ち切られ、同期の仕組みが古い画面担当に
/// 結び付いたまま次のテストへ残る。Avalonia は「既に付いていれば付け直さない」ため、次のテストの
/// 非同期の続きは古い画面担当に積まれて二度と戻らない（停止した記録を解析して確認した）。
///
/// 「部品が見つからない」例外を受け止めるのも同じ片づけのため。受け止めないと、残りの処理が
/// 次のテストの開始時に実行され、そのテストが一瞬で失敗する。テストの実行中は部品がそろって
/// いるので、この形の例外は片づけでしか出ない。
/// </summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder
        .Configure<Graft.App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .AfterSetup(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(null);
            AvaloniaSynchronizationContext.InstallIfNeeded();
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                if (e.Exception is InvalidOperationException
                    && e.Exception.Message.StartsWith("Unable to locate '", StringComparison.Ordinal))
                {
                    e.Handled = true;
                }
            };
        });
}
