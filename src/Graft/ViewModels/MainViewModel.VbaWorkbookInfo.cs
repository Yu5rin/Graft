using Graft.Core;
using Graft.Core.Vba;
using Graft.Features;

namespace Graft.ViewModels;

/// <summary>
/// <see cref="MainViewModel"/> の分割ファイル。ブックの情報（機能 A。仕様書_ブックの情報と依頼の観点 5.4）を
/// Excel から取る窓口。自動 Pull（<c>CreateVbaContextPull</c>）と同じ作りで、
/// <see cref="ContextCollectViewModel"/> に渡す。
/// <para>
/// 【設定は呼び出しのたびに読む】 設定画面での変更（<c>Vba.CollectWorkbookInfo</c>・行数・上限）を、プロジェクトを
/// 選び直さなくても反映するため。<c>Vba.Enabled</c> が false のとき・VBA でないプロジェクト・Null のブリッジでは、
/// 行そのものを出さず、Excel も呼ばない。
/// </para>
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// 指定のプロジェクトのブックの情報の窓口を作る。VBA プロジェクトでなければ null
    /// （通常のファイルプロジェクトの挙動は従来どおり。呼び出しも増えない）。
    /// </summary>
    private VbaWorkbookInfoSource? CreateVbaWorkbookInfoSource(Project project)
    {
        if (project.Vba is null) return null;
        return new VbaWorkbookInfoSource
        {
            IsAvailable = () => IsVbaActive(CurrentVbaProject(project)),
            SampleRows = () => _settings.Vba.WorkbookInfoSampleRows,
            // 設定は呼び出しのたびに読む（_settings は設定画面の変更で差し替わる）。依頼文を作る直前にも見るので、
            // オフにした直後のクイックコピーに古い取得結果が出ない。
            IsCollecting = () => _settings.Vba.CollectWorkbookInfo,
            MaxChars = () => _settings.Vba.WorkbookInfoMaxChars,
            AllMaxRows = () => _settings.Vba.WorkbookInfoAllMaxRows,
            AllMaxColumns = () => _settings.Vba.WorkbookInfoAllMaxColumns,
            FetchAsync = (views, ct) => FetchVbaWorkbookInfoAsync(project, views, ct),
            // リボン（customUI）。ブックのファイルを読むだけで Excel は呼ばない。設定は、ブックの情報の取得（CollectWorkbookInfo）に従う。
            FetchRibbonAsync = ct => FetchVbaRibbonAsync(project, ct),
            RibbonMaxChars = () => _settings.Vba.RibbonMaxChars,
            // いま紐付いているブック（一覧の最新）。収集のモデルが、取得と出力の直前に、取得に使ったブックと突き合わせる。
            CurrentWorkbookFullName = () => CurrentVbaProject(project).Vba?.WorkbookFullName,
            // 値が渡る見せ方を選ぶ確認は、ボタンの文言と既定を指定できる選択ダイアログ（VbaChoiceWindow）で出す。
            ChooseAsync = ChooseVbaOptionAsync,
        };
    }

    /// <summary>一覧を読み直した後の最新の Project（<see cref="VbaLink"/>）。無ければ渡されたもの。</summary>
    private Project CurrentVbaProject(Project project)
        => ProjectPane.Items.FirstOrDefault(i => i.Project.Id == project.Id)?.Project ?? project;

    private async Task<GraftResult<VbaWorkbookInfoSnapshot>?> FetchVbaWorkbookInfoAsync(
        Project project, VbaSheetViewSet views, CancellationToken ct)
    {
        var current = CurrentVbaProject(project);
        if (!IsVbaActive(current) || !_settings.Vba.CollectWorkbookInfo) return null;

        var vba = _settings.Vba;
        // シートごとの見せ方を、そのまま読み取りの指示にする。セルの値を読むのは、値が渡る見せ方のシートだけ
        // （構成だけ・出さないのシートは、ブリッジがセルを読まない）。
        var options = new VbaWorkbookInfoOptions(
            IncludeReferences: true,
            Views: views,
            MaxColumns: vba.WorkbookInfoMaxColumns,
            MaxCellChars: vba.WorkbookInfoMaxCellChars,
            MaxSheets: 100,
            // 呼び出し全体の時間切れ（E805）より手前で、読めた分を返すための予算（仕様書5.5）。
            Budget: TimeSpan.FromMilliseconds(vba.CallTimeoutMs * 2 / 3.0),
            AllMaxRows: vba.WorkbookInfoAllMaxRows,
            AllMaxColumns: vba.WorkbookInfoAllMaxColumns);

        var result = await _vbaBridge.ReadWorkbookInfoAsync(current.Vba!.WorkbookFullName, options, ct).ConfigureAwait(true);

        // ログには事実だけを残す。値そのものはログに書かない（社外秘を含みうるため。仕様書14章）。
        if (result.IsSuccess)
        {
            var withValues = result.Value.Sheets.Count(sheet => sheet.SampleRows.Count > 0 || sheet.HeaderRow.Count > 0 || sheet.Block is not null);
            Logger?.Info(
                "vba-workbook-info",
                withValues > 0
                    ? $"ブックの情報を取得しました（シート {result.Value.Sheets.Count} 枚、うち値を読んだシート {withValues} 枚）。"
                    : $"ブックの情報を取得しました（シート {result.Value.Sheets.Count} 枚。値は読んでいません）。",
                targetPath: current.Root);
        }
        else
        {
            Logger?.Warn("vba-workbook-info", "ブックの情報を取得できませんでした。", targetPath: current.Root);
        }

        return result;
    }

    /// <summary>
    /// リボン（customUI）を読む処理。既定はブックのファイルを実際に読む（<see cref="VbaRibbonCollector.CollectAsync"/>）。
    /// テストは、Excel の代役（<c>FakeVbaBridge</c>）が開いている「ブック」には実ファイルが無いので、これを差し替えて
    /// 一時ファイルの zip を読ませる。引数は（ブックのフルパス, VBA のミラーのフォルダ, 取り消し）。
    /// </summary>
    internal Func<string, string, CancellationToken, Task<VbaRibbonSnapshot>> VbaRibbonReader { get; set; } =
        (workbookPath, mirrorRoot, ct) => VbaRibbonCollector.CollectAsync(workbookPath, mirrorRoot, null, ct);

    /// <summary>
    /// リボン（customUI）を読んで取得結果にする。<b>null は「取得しない」</b>（VBA が使えない・設定でブックの情報の取得がオフ）。
    /// 例外にはしない（<see cref="VbaRibbonCollector"/> が失敗を結果の種類で返す）。
    /// </summary>
    private async Task<VbaRibbonSnapshot?> FetchVbaRibbonAsync(Project project, CancellationToken ct)
    {
        var current = CurrentVbaProject(project);
        if (!IsVbaActive(current) || !_settings.Vba.CollectWorkbookInfo) return null;

        // 【ミラーにリボンのファイルがあれば、そちらを読む】 仕様書 16.14。機能 F でミラーに CustomUI/*.xml ができると、AI がパッチを
        // 書く相手はミラーのファイルになる。依頼文に出す XML をブックから読むと、未反映のあいだ古い XML を見せてしまう。
        // ミラーに無い（customUI の無いブック・設定 Vba.RibbonEditEnabled がオフ・まだ取り込んでいない）ときは、15 章のままブックを読む。
        var mirrorFiles = await VbaSync.Ribbon.ReadForContextAsync(current, ct).ConfigureAwait(true);
        var snapshot = mirrorFiles is { Count: > 0 }
            ? await VbaRibbonCollector.CollectFromMirrorAsync(current.Vba!.WorkbookFullName, current.Root, mirrorFiles, null, ct).ConfigureAwait(true)
            : await VbaRibbonReader(current.Vba!.WorkbookFullName, current.Root, ct).ConfigureAwait(true);

        // ログには事実だけを残す。XML の中身・label はログに書かない（業務名を含みうるため。仕様書14章）。
        Logger?.Info(
            "vba-ribbon",
            snapshot.Status == VbaRibbonReadStatus.Ok
                ? $"リボン（customUI）を{(snapshot.IsFromMirror ? "Graft のファイルから" : string.Empty)}読みました（部品 {snapshot.Parts.Count} 件、コールバック {snapshot.Callbacks.Count} 件）。"
                : $"リボン（customUI）は読んでいません（{snapshot.Status}）。",
            targetPath: current.Root);
        return snapshot;
    }
}
