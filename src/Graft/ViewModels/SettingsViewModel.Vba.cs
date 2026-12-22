using System.Globalization;
using Graft.Core;
using Graft.Infra;
using Graft.Platform;

namespace Graft.ViewModels;

/// <summary>
/// <see cref="SettingsViewModel"/> の分割ファイル。「VBA 連携」タブ（仕様書_VBA連携 8章）の編集用プロパティ。
/// <para>
/// 【P1 では持ち回りだけだった】 P1 の時点では、設定画面のパネルが無いので、読み込んだ <c>Vba</c> を
/// そのまま保持して保存時に引き継ぐだけだった（<c>BuildSettingsFromFields</c> が <c>new Settings</c> で全項目を
/// 組み立て直すため、引き継がないと別の項目の保存のたびに既定値へ戻る）。パネルを作った今は、5項目（Q2 でブックの情報の5項目を追加）を
/// 他のタブと同じ編集用プロパティ（<c>SetEditableProperty</c> で即時反映）にして、読み込みと組み立てを往復させる。
/// </para>
/// </summary>
public sealed partial class SettingsViewModel
{
    private bool _vbaEnabled = true;
    private bool _vbaPullOnContextOpen = true;
    private bool _vbaPullBeforeDryRun = true;
    private string _vbaComTimeoutMsText = "5000";
    private string _vbaCallTimeoutMsText = "30000";
    private bool _vbaCollectWorkbookInfo = true;
    private string _vbaWorkbookInfoSampleRowsText = "5";
    private string _vbaWorkbookInfoMaxColumnsText = "30";
    private string _vbaWorkbookInfoMaxCellCharsText = "60";
    private string _vbaWorkbookInfoMaxCharsText = "20000";
    private string _vbaWorkbookInfoAllMaxRowsText = "500";
    private string _vbaWorkbookInfoAllMaxColumnsText = "50";
    private string _vbaRibbonMaxCharsText = "30000";
    private string _vbaRescueMaxGenerationsText = "20";
    private string _vbaRescueMaxTotalMBText = "50";
    private bool _vbaRibbonEditEnabled = true;
    private string _vbaWorkbookBackupMaxGenerationsText = "5";
    private string _vbaWorkbookBackupMaxTotalMBText = "500";
    private string _vbaWorkbookSaveOpenTimeoutMsText = "120000";

    /// <summary>
    /// この環境で VBA 連携が使えるかを調べる窓口。既定は <c>PlatformServices.Current.Vba</c>（Windows 以外では Null 実装で false）。
    /// テストがこの環境の判定を差し替えられるよう、プロパティで持つ。
    /// </summary>
    public Func<bool> VbaSupportProbe { get; set; } = static () => PlatformServices.Current.Vba.IsSupported;

    /// <summary>VBA 連携がこの環境で使えるか。使えないときは、パネルの中身を出さず <see cref="VbaUnsupportedText"/> だけを出す。</summary>
    public bool IsVbaSupported => VbaSupportProbe();

    /// <summary><see cref="IsVbaSupported"/> の反対（パネルの案内文の表示条件に使う）。</summary>
    public bool IsVbaUnsupported => !IsVbaSupported;

    /// <summary>使えない環境でパネル全体に出す文言。E706 の実際の文言（仕様書_VBA連携 8章・9章）。</summary>
    public string VbaUnsupportedText => ErrorCatalog.SummaryOf(ErrorCode.E706);

    /// <summary>機能全体の有効・無効（<c>Vba.Enabled</c>）。オフのときは COM を一切呼ばず、VBA プロジェクトも普通のファイルプロジェクトとして扱う。</summary>
    public bool VbaEnabled { get => _vbaEnabled; set => SetEditableProperty(ref _vbaEnabled, value); }

    /// <summary>コンテキスト収集の前に Excel から自動で取り込む（<c>Vba.PullOnContextOpen</c>）。</summary>
    public bool VbaPullOnContextOpen { get => _vbaPullOnContextOpen; set => SetEditableProperty(ref _vbaPullOnContextOpen, value); }

    /// <summary>解析の直前に Excel から自動で取り込む（<c>Vba.PullBeforeDryRun</c>）。</summary>
    public bool VbaPullBeforeDryRun { get => _vbaPullBeforeDryRun; set => SetEditableProperty(ref _vbaPullBeforeDryRun, value); }

    /// <summary>COM の再試行の上限（ミリ秒。<c>Vba.ComTimeoutMs</c>）。範囲 1000〜30000。</summary>
    public string VbaComTimeoutMsText
    {
        get => _vbaComTimeoutMsText;
        set { if (SetEditableProperty(ref _vbaComTimeoutMsText, value)) OnPropertyChanged(nameof(VbaComTimeoutSecText)); }
    }

    /// <summary>画面の欄（秒）。保存する値は <see cref="VbaComTimeoutMsText"/>（ミリ秒）のまま。</summary>
    public string VbaComTimeoutSecText { get => MsToSecondsText(_vbaComTimeoutMsText); set => VbaComTimeoutMsText = SecondsToMsText(value); }

    /// <summary>COM 呼び出し全体の時間切れ（ミリ秒。<c>Vba.CallTimeoutMs</c>）。範囲 5000〜120000。</summary>
    public string VbaCallTimeoutMsText
    {
        get => _vbaCallTimeoutMsText;
        set { if (SetEditableProperty(ref _vbaCallTimeoutMsText, value)) OnPropertyChanged(nameof(VbaCallTimeoutSecText)); }
    }

    /// <summary>画面の欄（秒）。保存する値は <see cref="VbaCallTimeoutMsText"/>（ミリ秒）のまま。</summary>
    public string VbaCallTimeoutSecText { get => MsToSecondsText(_vbaCallTimeoutMsText); set => VbaCallTimeoutMsText = SecondsToMsText(value); }

    /// <summary>
    /// コンテキスト収集・依頼文コピーでブックの情報（シート・テーブル・名前・見出し・参照設定）を取る
    /// （<c>Vba.CollectWorkbookInfo</c>。仕様書_ブックの情報と依頼の観点 9章）。オフのときは Excel を呼ばない。
    /// </summary>
    public bool VbaCollectWorkbookInfo { get => _vbaCollectWorkbookInfo; set => SetEditableProperty(ref _vbaCollectWorkbookInfo, value); }

    /// <summary>「見出し＋N 行」の N の既定（<c>Vba.WorkbookInfoSampleRows</c>）。範囲 1〜20。</summary>
    public string VbaWorkbookInfoSampleRowsText { get => _vbaWorkbookInfoSampleRowsText; set => SetEditableProperty(ref _vbaWorkbookInfoSampleRowsText, value); }

    /// <summary>見出し・見本の最大列数（<c>Vba.WorkbookInfoMaxColumns</c>）。範囲 5〜100。</summary>
    public string VbaWorkbookInfoMaxColumnsText { get => _vbaWorkbookInfoMaxColumnsText; set => SetEditableProperty(ref _vbaWorkbookInfoMaxColumnsText, value); }

    /// <summary>1 セルの最大文字数（<c>Vba.WorkbookInfoMaxCellChars</c>）。範囲 10〜500。</summary>
    public string VbaWorkbookInfoMaxCellCharsText { get => _vbaWorkbookInfoMaxCellCharsText; set => SetEditableProperty(ref _vbaWorkbookInfoMaxCellCharsText, value); }

    /// <summary>ブックの情報の出力全体の最大文字数（<c>Vba.WorkbookInfoMaxChars</c>）。範囲 2000〜100000。</summary>
    public string VbaWorkbookInfoMaxCharsText { get => _vbaWorkbookInfoMaxCharsText; set => SetEditableProperty(ref _vbaWorkbookInfoMaxCharsText, value); }

    /// <summary>シートの見せ方「全部」「範囲を指定」の最大行数（<c>Vba.WorkbookInfoAllMaxRows</c>）。範囲 10〜5000。</summary>
    public string VbaWorkbookInfoAllMaxRowsText { get => _vbaWorkbookInfoAllMaxRowsText; set => SetEditableProperty(ref _vbaWorkbookInfoAllMaxRowsText, value); }

    /// <summary>シートの見せ方「全部」「範囲を指定」の最大列数（<c>Vba.WorkbookInfoAllMaxColumns</c>）。範囲 5〜200。</summary>
    public string VbaWorkbookInfoAllMaxColumnsText { get => _vbaWorkbookInfoAllMaxColumnsText; set => SetEditableProperty(ref _vbaWorkbookInfoAllMaxColumnsText, value); }

    /// <summary>1 モジュールあたりの自動控えの世代数（<c>Vba.RescueMaxGenerations</c>）。範囲 1〜200。</summary>
    public string VbaRescueMaxGenerationsText { get => _vbaRescueMaxGenerationsText; set => SetEditableProperty(ref _vbaRescueMaxGenerationsText, value); }

    /// <summary>リボン（customUI）の XML の全文を依頼文に載せる最大文字数（<c>Vba.RibbonMaxChars</c>）。範囲 2000〜200000。</summary>
    public string VbaRibbonMaxCharsText { get => _vbaRibbonMaxCharsText; set => SetEditableProperty(ref _vbaRibbonMaxCharsText, value); }

    /// <summary>控え全体の容量（MB。<c>Vba.RescueMaxTotalMB</c>）。範囲 5〜1000。</summary>
    public string VbaRescueMaxTotalMBText { get => _vbaRescueMaxTotalMBText; set => SetEditableProperty(ref _vbaRescueMaxTotalMBText, value); }

    // 【リボンの書き換えの 4 項目（仕様書_ブックの情報と依頼の観点 16.13）】 段階 F1 では設定画面（VbaSettingsView）に欄を出さない
    // （機能がまだ使えないのに欄だけあると、利用者が効くと思って変えてしまう）。それでも編集用プロパティを持つのは、
    // BuildSettingsFromFields が new Settings で全項目を組み立て直すため。持たないと、ほかの項目を保存するたびに、
    // settings.json に手で書いた値や、後の版で設定画面から変えた値が既定値へ戻る（P1 の「持ち回り」と同じ理由）。

    /// <summary>リボンをミラーのファイルとして扱う（<c>Vba.RibbonEditEnabled</c>）。</summary>
    public bool VbaRibbonEditEnabled { get => _vbaRibbonEditEnabled; set => SetEditableProperty(ref _vbaRibbonEditEnabled, value); }

    /// <summary>ブックの丸ごとの控えの世代数（<c>Vba.WorkbookBackupMaxGenerations</c>）。範囲 1〜50。</summary>
    public string VbaWorkbookBackupMaxGenerationsText { get => _vbaWorkbookBackupMaxGenerationsText; set => SetEditableProperty(ref _vbaWorkbookBackupMaxGenerationsText, value); }

    /// <summary>ブックの丸ごとの控えの合計の容量（MB。<c>Vba.WorkbookBackupMaxTotalMB</c>）。範囲 50〜20000。</summary>
    public string VbaWorkbookBackupMaxTotalMBText { get => _vbaWorkbookBackupMaxTotalMBText; set => SetEditableProperty(ref _vbaWorkbookBackupMaxTotalMBText, value); }

    /// <summary>ブックの保存・開き直しの時間切れ（ミリ秒。<c>Vba.WorkbookSaveOpenTimeoutMs</c>）。範囲 30000〜600000。</summary>
    public string VbaWorkbookSaveOpenTimeoutMsText
    {
        get => _vbaWorkbookSaveOpenTimeoutMsText;
        set { if (SetEditableProperty(ref _vbaWorkbookSaveOpenTimeoutMsText, value)) OnPropertyChanged(nameof(VbaWorkbookSaveOpenTimeoutSecText)); }
    }

    /// <summary>画面の欄（秒）。保存する値は <see cref="VbaWorkbookSaveOpenTimeoutMsText"/>（ミリ秒）のまま。</summary>
    public string VbaWorkbookSaveOpenTimeoutSecText { get => MsToSecondsText(_vbaWorkbookSaveOpenTimeoutMsText); set => VbaWorkbookSaveOpenTimeoutMsText = SecondsToMsText(value); }

    /// <summary>読み込んだ設定を編集用プロパティへ映す（<c>PopulateEditableFields</c> から呼ぶ）。</summary>
    private void PopulateVbaFields(Settings s)
    {
        var vba = s.Vba ?? new VbaSettings();
        VbaEnabled = vba.Enabled;
        VbaPullOnContextOpen = vba.PullOnContextOpen;
        VbaPullBeforeDryRun = vba.PullBeforeDryRun;
        VbaComTimeoutMsText = vba.ComTimeoutMs.ToString(CultureInfo.InvariantCulture);
        VbaCallTimeoutMsText = vba.CallTimeoutMs.ToString(CultureInfo.InvariantCulture);
        VbaCollectWorkbookInfo = vba.CollectWorkbookInfo;
        VbaWorkbookInfoSampleRowsText = vba.WorkbookInfoSampleRows.ToString(CultureInfo.InvariantCulture);
        VbaWorkbookInfoMaxColumnsText = vba.WorkbookInfoMaxColumns.ToString(CultureInfo.InvariantCulture);
        VbaWorkbookInfoMaxCellCharsText = vba.WorkbookInfoMaxCellChars.ToString(CultureInfo.InvariantCulture);
        VbaWorkbookInfoMaxCharsText = vba.WorkbookInfoMaxChars.ToString(CultureInfo.InvariantCulture);
        VbaWorkbookInfoAllMaxRowsText = vba.WorkbookInfoAllMaxRows.ToString(CultureInfo.InvariantCulture);
        VbaWorkbookInfoAllMaxColumnsText = vba.WorkbookInfoAllMaxColumns.ToString(CultureInfo.InvariantCulture);
        VbaRibbonMaxCharsText = vba.RibbonMaxChars.ToString(CultureInfo.InvariantCulture);
        VbaRescueMaxGenerationsText = vba.RescueMaxGenerations.ToString(CultureInfo.InvariantCulture);
        VbaRescueMaxTotalMBText = vba.RescueMaxTotalMB.ToString(CultureInfo.InvariantCulture);
        VbaRibbonEditEnabled = vba.RibbonEditEnabled;
        VbaWorkbookBackupMaxGenerationsText = vba.WorkbookBackupMaxGenerations.ToString(CultureInfo.InvariantCulture);
        VbaWorkbookBackupMaxTotalMBText = vba.WorkbookBackupMaxTotalMB.ToString(CultureInfo.InvariantCulture);
        VbaWorkbookSaveOpenTimeoutMsText = vba.WorkbookSaveOpenTimeoutMs.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>編集用プロパティから <see cref="VbaSettings"/> を組み立てる（<c>BuildSettingsFromFields</c> から呼ぶ）。</summary>
    private VbaSettings BuildVbaSettings() => new()
    {
        Enabled = _vbaEnabled,
        PullOnContextOpen = _vbaPullOnContextOpen,
        PullBeforeDryRun = _vbaPullBeforeDryRun,
        ComTimeoutMs = ParseInt(_vbaComTimeoutMsText),
        CallTimeoutMs = ParseInt(_vbaCallTimeoutMsText),
        CollectWorkbookInfo = _vbaCollectWorkbookInfo,
        WorkbookInfoSampleRows = ParseInt(_vbaWorkbookInfoSampleRowsText),
        WorkbookInfoMaxColumns = ParseInt(_vbaWorkbookInfoMaxColumnsText),
        WorkbookInfoMaxCellChars = ParseInt(_vbaWorkbookInfoMaxCellCharsText),
        WorkbookInfoMaxChars = ParseInt(_vbaWorkbookInfoMaxCharsText),
        WorkbookInfoAllMaxRows = ParseInt(_vbaWorkbookInfoAllMaxRowsText),
        WorkbookInfoAllMaxColumns = ParseInt(_vbaWorkbookInfoAllMaxColumnsText),
        RibbonMaxChars = ParseInt(_vbaRibbonMaxCharsText),
        RescueMaxGenerations = ParseInt(_vbaRescueMaxGenerationsText),
        RescueMaxTotalMB = ParseInt(_vbaRescueMaxTotalMBText),
        RibbonEditEnabled = _vbaRibbonEditEnabled,
        WorkbookBackupMaxGenerations = ParseInt(_vbaWorkbookBackupMaxGenerationsText),
        WorkbookBackupMaxTotalMB = ParseInt(_vbaWorkbookBackupMaxTotalMBText),
        WorkbookSaveOpenTimeoutMs = ParseInt(_vbaWorkbookSaveOpenTimeoutMsText),
    };

    // 【待ち時間は画面では秒】 settings.json のキー・単位はミリ秒のまま変えず、画面の文字列だけを換算する。
    // ミリ秒÷1000 は小数3桁で必ず表しきれるので、1234 ミリ秒のような端数の値も「開いて閉じただけ」では変わらない。
    // 数として読めない入力はそのまま持ち、保存前の検証（範囲外）に任せる（黙って直さない）。
    private static string MsToSecondsText(string msText)
        => int.TryParse(msText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            ? (ms / 1000m).ToString("0.###", CultureInfo.InvariantCulture)
            : msText;

    private static string SecondsToMsText(string? secondsText)
    {
        const NumberStyles Style = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite
            | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!decimal.TryParse(secondsText, Style, CultureInfo.InvariantCulture, out var seconds)) return secondsText ?? string.Empty;

        // 桁あふれする大きな値は、範囲外として扱える端の値へ寄せる（そのまま持つとミリ秒の値として読まれる）。
        var ms = Math.Abs(seconds) > 1_000_000_000m ? int.MaxValue : Math.Clamp(Math.Round(seconds * 1000m), int.MinValue, int.MaxValue);
        return ((int)ms).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 「詳しい調整」の中の欄に検証の問題があるか。パネル（VbaSettingsView）が、閉じたままの欄を開くために見る。
    /// VBA 連携で検証に引っかかるのは数値の欄だけで、数値の欄はすべて「詳しい調整」の中にある。
    /// </summary>
    public bool HasVbaDetailIssue { get; private set; }

    private void UpdateVbaDetailIssue(IEnumerable<GraftIssue> issues)
    {
        HasVbaDetailIssue = issues.Any(i => i.Detail?.StartsWith("vba.", StringComparison.Ordinal) == true);
        // 値が同じでも知らせる（利用者が折りたたんだあと、同じ誤りがもう一度出たときにも開くため）。
        OnPropertyChanged(nameof(HasVbaDetailIssue));
    }

    /// <summary>
    /// 保存前の検証の文言のうち、待ち時間の3欄のものは、画面の単位（秒）で言い直す。
    /// 元の文言は settings.json のキーとミリ秒で書かれていて、秒の欄に打った値と合わないため。
    /// </summary>
    private GraftIssue ToScreenUnits(GraftIssue issue)
    {
        var detail = issue.Detail ?? string.Empty;
        string? text =
            detail.StartsWith("vba.callTimeoutMs ", StringComparison.Ordinal) && detail.Contains("未満", StringComparison.Ordinal)
                ? "「呼び出し全体の時間切れ」は「再試行の上限」以上の秒数にしてください。"
            : detail.StartsWith("vba.comTimeoutMs ", StringComparison.Ordinal)
                ? $"「再試行の上限」は 1〜30 秒の範囲で指定してください（入力: {VbaComTimeoutSecText}）。"
            : detail.StartsWith("vba.callTimeoutMs ", StringComparison.Ordinal)
                ? $"「呼び出し全体の時間切れ」は 5〜120 秒の範囲で指定してください（入力: {VbaCallTimeoutSecText}）。"
            : detail.StartsWith("vba.workbookSaveOpenTimeoutMs ", StringComparison.Ordinal)
                ? $"「ブックの保存・開き直しの時間切れ」は 30〜600 秒の範囲で指定してください（入力: {VbaWorkbookSaveOpenTimeoutSecText}）。"
            : null;
        return text is null ? issue : issue with { Detail = text + "この値は保存されていません。" };
    }
}
