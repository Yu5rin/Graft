using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;

namespace Graft.Views;

/// <summary>
/// ホットキーの欄で、押されたキーの組み合わせをそのまま読み取る添付ビヘイビア。
/// 以前は「Ctrl+Alt+V」のようにキー名を手で打つ必要があった。
///
/// 書き出す文字列は、登録側の解析（<c>WindowsGlobalHotkeys</c>・<c>LinuxGlobalHotkeys</c> の
/// ParseGesture）が読める「修飾キー1つ以上＋英数字か F1〜F24 を1つ」に限る。それ以外の組み合わせは
/// 押しても欄を変えない（読めない値を保存して、登録の失敗で知らせるより分かりやすい）。
///
/// 欄は読み取り専用にし、IME も切る（IME がオンだと Key が ImeProcessed になり、文字が入ってしまう）。
/// それでも ImeProcessed で届いた場合は、物理キーから読む。
///
/// Tab・Shift+Tab（欄の移動）、Esc（画面を閉じる）、Alt+F4 は読み取らずにそのまま通す。
/// なお、OS 全体に登録されているキーは OS が先に受け取るため、欄を操作している間は設定画面が
/// 登録を外す（<c>SettingsWindow.SuspendHotkeysWhileCapturing</c>）。
/// </summary>
public static class HotkeyCaptureBehavior
{
    /// <summary>true を設定した TextBox を、キーの読み取り欄にする。</summary>
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<TextBox, bool>("IsEnabled", typeof(HotkeyCaptureBehavior));

    public static bool GetIsEnabled(TextBox textBox) => textBox.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(TextBox textBox, bool value) => textBox.SetValue(IsEnabledProperty, value);

    static HotkeyCaptureBehavior()
    {
        IsEnabledProperty.Changed.AddClassHandler<TextBox>(OnIsEnabledChanged);
    }

    private static void OnIsEnabledChanged(TextBox textBox, AvaloniaPropertyChangedEventArgs e)
    {
        textBox.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        var enabled = e.NewValue is true;
        textBox.IsReadOnly = enabled;
        InputMethod.SetIsInputMethodEnabled(textBox, !enabled);
        // TextBox 自身のキー処理（コピー・全選択など）より先に受け取るため、トンネルで受ける。
        if (enabled) textBox.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    private static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox) return;

        var key = e.Key is Key.ImeProcessed or Key.DeadCharProcessed or Key.None ? FromPhysicalKey(e.PhysicalKey) : e.Key;
        if (key is Key.Tab or Key.Escape) return;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
        {
            e.Handled = true; // 修飾キーだけのうちは決めない。
            return;
        }

        if (key is Key.Delete or Key.Back && e.KeyModifiers == KeyModifiers.None)
        {
            Commit(textBox, string.Empty);
            e.Handled = true;
            return;
        }

        if (key == Key.F4 && e.KeyModifiers == KeyModifiers.Alt) return;

        var gesture = ToGesture(key, e.KeyModifiers);
        if (gesture is null) return;

        Commit(textBox, gesture);
        e.Handled = true;
    }

    /// <summary>登録側が読める書式にする。読めない組み合わせは null。</summary>
    public static string? ToGesture(Key key, KeyModifiers modifiers)
    {
        var name = key switch
        {
            >= Key.A and <= Key.Z => key.ToString(),
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            >= Key.F1 and <= Key.F24 => key.ToString(),
            _ => null, // テンキーの数字は、登録側では上段の数字キーになってしまうので受けない。
        };
        if (name is null || modifiers == KeyModifiers.None) return null;

        var parts = new List<string>(5);
        if (modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        parts.Add(name);
        return string.Join('+', parts);
    }

    private static Key FromPhysicalKey(PhysicalKey physical) => physical switch
    {
        >= PhysicalKey.A and <= PhysicalKey.Z => Key.A + (physical - PhysicalKey.A),
        >= PhysicalKey.Digit0 and <= PhysicalKey.Digit9 => Key.D0 + (physical - PhysicalKey.Digit0),
        >= PhysicalKey.F1 and <= PhysicalKey.F24 => Key.F1 + (physical - PhysicalKey.F1),
        PhysicalKey.Tab => Key.Tab,
        PhysicalKey.Escape => Key.Escape,
        PhysicalKey.Delete => Key.Delete,
        PhysicalKey.Backspace => Key.Back,
        _ => Key.None,
    };

    private static void Commit(TextBox textBox, string text)
    {
        textBox.SetCurrentValue(TextBox.TextProperty, text);
        BindingOperations.GetBindingExpressionBase(textBox, TextBox.TextProperty)?.UpdateSource();
    }
}
