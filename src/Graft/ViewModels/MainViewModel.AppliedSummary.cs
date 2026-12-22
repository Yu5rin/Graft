using System.Collections.Specialized;

namespace Graft.ViewModels;

/// <summary>
/// <see cref="MainViewModel"/> の分割ファイル。接ぎ木パネルに出す2つの状態を持つ。
///
/// 1. 解析結果があるかどうか（<see cref="HasAnalysisResult"/>）。結果への操作ボタンは、結果があるときだけ出す。
/// 2. 直前の適用の結果（「N件を適用しました／変更を見る／元に戻す」）。ステータスバーの通知は6秒で消え、
///    一覧は空の案内に戻るため、次の操作（解析・破棄・取り消し・プロジェクトの切り替え）まで残す。
/// </summary>
public sealed partial class MainViewModel
{
    private string _appliedSummaryText = string.Empty;
    private string? _appliedSummaryProjectId;

    /// <summary>解析結果（ドライランの前後を含む）があるかどうか。「破棄」が押せる条件と同じ。</summary>
    public bool HasAnalysisResult => _currentPatch is not null || _dryRun is not null;

    /// <summary>直前の適用の結果の文。出すものが無ければ空文字列。</summary>
    public string AppliedSummaryText
    {
        get => _appliedSummaryText;
        private set => SetProperty(ref _appliedSummaryText, value, () => OnPropertyChanged(nameof(HasAppliedSummary)));
    }

    /// <summary>直前の適用の結果を出すかどうか。</summary>
    public bool HasAppliedSummary => _appliedSummaryText.Length > 0;

    private void ShowAppliedSummary(int count, int revision, string? projectId)
    {
        _appliedSummaryProjectId = projectId;
        AppliedSummaryText = $"{count}件を適用しました（r{revision}）";
    }

    private void ClearAppliedSummary() => AppliedSummaryText = string.Empty;

    private void WireAppliedSummary()
    {
        ((INotifyCollectionChanged)Blocks).CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasAnalysisResult));
        ProjectPane.ProjectSelected += (_, _) =>
        {
            if (ProjectPane.SelectedItem?.Project.Id != _appliedSummaryProjectId) ClearAppliedSummary();
        };
        ProjectPane.SelectionCleared += (_, _) => ClearAppliedSummary();
    }
}
