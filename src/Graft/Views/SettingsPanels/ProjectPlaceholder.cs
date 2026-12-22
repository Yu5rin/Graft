using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Graft.Views.SettingsPanels;

/// <summary>
/// プロジェクトの選択欄が未選択のときに、欄の上へ重ねて出す案内。空白のままだと、登録が無いのか
/// 選び忘れなのかが分からないため。このアプリの ComboBox の書式は PlaceholderText を描かないので
/// （Themes/Controls.Input.axaml の ControlTemplate）、重ねる部品で出す。
/// </summary>
public sealed class ProjectPlaceholder : TextBlock
{
    public static readonly StyledProperty<int> ProjectCountProperty =
        AvaloniaProperty.Register<ProjectPlaceholder, int>(nameof(ProjectCount));

    public static readonly StyledProperty<object?> SelectedProperty =
        AvaloniaProperty.Register<ProjectPlaceholder, object?>(nameof(Selected));

    public ProjectPlaceholder()
    {
        // クリックは下の選択欄へ通す。
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(9, 0, 30, 0);
        TextTrimming = TextTrimming.CharacterEllipsis;
        Update();
    }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public int ProjectCount
    {
        get => GetValue(ProjectCountProperty);
        set => SetValue(ProjectCountProperty, value);
    }

    public object? Selected
    {
        get => GetValue(SelectedProperty);
        set => SetValue(SelectedProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ProjectCountProperty || change.Property == SelectedProperty) Update();
    }

    private void Update()
    {
        Text = ProjectCount == 0 ? "プロジェクトがありません" : "選んでください";
        IsVisible = Selected is null;
    }
}
