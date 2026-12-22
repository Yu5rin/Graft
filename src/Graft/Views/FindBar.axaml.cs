using Avalonia.Controls;
using Avalonia.Input;

namespace Graft.Views;

/// <summary>取扱説明書・最新のログの窓で共通の検索欄。</summary>
public partial class FindBar : UserControl
{
    public FindBar()
    {
        InitializeComponent();
        QueryBox.TextChanged += (_, _) => QueryChanged?.Invoke();
        PreviousButton.Click += (_, _) => StepRequested?.Invoke(-1);
        NextButton.Click += (_, _) => StepRequested?.Invoke(1);
        CloseFindButton.Click += (_, _) => Close();
    }

    /// <summary>探す語が変わった。</summary>
    public event Action? QueryChanged;

    /// <summary>次（+1）・前（-1）の一致へ。</summary>
    public event Action<int>? StepRequested;

    /// <summary>検索欄を閉じた。</summary>
    public event Action? Closed;

    public string Query => IsVisible ? QueryBox.Text ?? string.Empty : string.Empty;

    public void Open()
    {
        IsVisible = true;
        // 一度も表示していない間は中身が画面の木に載っておらず、フォーカスを移せない。組み立ててから移す。
        UpdateLayout();
        QueryBox.Focus();
        QueryBox.SelectAll();
        QueryChanged?.Invoke();
    }

    public void Close()
    {
        IsVisible = false;
        Closed?.Invoke();
    }

    /// <summary>何件中の何件目かを出す。語が空のときは何も出さない。</summary>
    public void ShowCount(int current, int total)
        => CountText.Text = Query.Length == 0 ? string.Empty : total == 0 ? "見つかりません" : $"{current}/{total}";

    /// <summary>
    /// 窓のトンネル段階のキー処理から呼ぶ。扱ったら true。Enter を処理済みにすることで、窓の既定ボタン
    /// （閉じる）が検索欄の Enter で押されないようにする。Escape も、窓を閉じる前にまず検索欄を閉じる。
    /// </summary>
    public bool HandleKey(KeyEventArgs e)
    {
        if (e.Key == Key.F && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
        {
            Open();
        }
        else if (IsVisible && e.Key == Key.Escape)
        {
            Close();
        }
        else if (IsVisible && e.Key == Key.Enter && QueryBox.IsFocused)
        {
            StepRequested?.Invoke((e.KeyModifiers & KeyModifiers.Shift) != 0 ? -1 : 1);
        }
        else
        {
            return false;
        }

        e.Handled = true;
        return true;
    }
}
