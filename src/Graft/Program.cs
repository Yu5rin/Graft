using Avalonia;

namespace Graft;

/// <summary>
/// クロスプラットフォーム版のエントリポイント（仕様書v2.1 2.1）。
/// Windows / Linux のいずれでも同じ実行ファイル構成で起動する。
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 更新の「適用する役」と二重起動の判定は、画面のライブラリを読み込む前に済ませる（StartupGate 参照）。
        if (StartupGate.Enter(args) is { } exitCode) return exitCode;

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return Environment.ExitCode;
    }

    /// <summary>デザイナと headless テストの双方から参照する共通のアプリ構築。</summary>
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
