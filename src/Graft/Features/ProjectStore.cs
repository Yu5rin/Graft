using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Graft.Core;
using Graft.Core.Vba;
using Graft.Infra;
using Graft.Platform;

namespace Graft.Features;

/// <summary>
/// projects.json の読み書きと、登録・検証・並べ替えといったプロジェクト管理の
/// 基本操作を提供する。仕様書3.1・3.2に対応する。
/// </summary>
public sealed class ProjectStore
{
    private readonly AppPaths _paths;
    private readonly JsonFileStore _store;

    /// <summary>
    /// projects.json 1ファイルにつき1本の排他ゲート。
    ///
    /// 【なぜ必要か（実測した不具合）】 このクラスの更新系メソッドはいずれも
    /// 「LoadAsync → 加工 → SaveAsync」という読み書き分離の形をしている。この間に排他が
    /// 無かったため、同一プロセス内で並行して呼ばれると後勝ちの全件上書きが起き、実際に次の
    /// データ不整合を計測できた。
    /// ・<see cref="ConsumeNextRevisionAsync"/> を20並行 → 20件すべてが同じ 1 を返し、
    ///   nextRevision は 21 ではなく 2 にしかならなかった（＝同じリビジョン番号の
    ///   バックアップフォルダを複数の適用が同時に読み書きする。履歴と実体の対応が壊れ、
    ///   「ここまで戻す」で戻せない世代ができる）。
    /// ・<see cref="RegisterAsync"/> を（別々のフォルダで）10並行 → projects.json に
    ///   10件中2件しか残らなかった（＝登録したはずのフォルダが一覧から消える）。
    ///
    /// 【なぜインスタンスのフィールドではなく静的な辞書か】 <c>ProjectStore</c> は
    /// アプリ内で1個ではない（StartupCoordinator・SettingsViewModel・OnboardingWindow が
    /// それぞれ <c>new ProjectStore(appPaths)</c> している）。インスタンスごとの
    /// <see cref="SemaphoreSlim"/> では、別インスタンス同士が同じ projects.json を
    /// 同時に書く経路を塞げない。そのため「対象ファイルのパス」をキーにした静的な辞書で
    /// ゲートを共有する。テストは互いに別の一時フォルダを使うため、キーが異なり
    /// テスト同士が不要に直列化されることもない。
    ///
    /// 【どこまで守るか】 守るのは<b>同一プロセス内</b>の並行実行だけで、プロセスをまたぐ
    /// 排他（別プロセスのGraftが同じprojects.jsonを書く）は対象外。多重起動は
    /// <c>SingleInstanceGuard.TryAcquireSingleInstanceAsync</c> が別途防いでいるため、
    /// ここではプロセス内で十分と判断した（ファイルロックを持ち込むと、異常終了時に
    /// ロックが残って起動不能になる副作用のほうが実害が大きい）。
    ///
    /// 【破棄しない理由】 このゲートはプロセスの寿命いっぱい生き、複数の
    /// <c>ProjectStore</c> インスタンスで共有される。したがって <c>ProjectStore</c> は
    /// <see cref="IDisposable"/> を実装しない。もし実装して1つのインスタンスの破棄で
    /// ゲートを Dispose すると、同じファイルを見ている他のインスタンスが
    /// <see cref="ObjectDisposedException"/> で壊れる。エントリ数はデータフォルダの数
    /// （実質1〜数個）にとどまるため、解放しなくても問題にならない。
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileGates = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _gate;

    /// <summary>
    /// このストアが使うデータ保存先。VBA 連携の同期状態（<see cref="VbaSyncStateStore"/>）やミラーの既定の場所を、
    /// プロジェクトのストアと同じ保存先に揃えるために公開する（<c>MainViewModel</c> が <c>VbaSyncService</c> を作るときに使う）。
    /// </summary>
    public AppPaths Paths => _paths;

    public ProjectStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _store = new JsonFileStore();
        _gate = FileGates.GetOrAdd(NormalizeGateKey(_paths.ProjectsFilePath), static _ => new SemaphoreSlim(1, 1));
    }

    /// <summary>
    /// ゲート辞書のキーを作る。パスの比較規則は<see cref="NormalizeRootForHash"/>と同じ方針で
    /// プラットフォームへ委ねる（Windowsは大文字小文字を区別しないため小文字化し、区別する
    /// Linuxではそのまま使う）。キーが割れると同じファイルに別々のゲートが割り当たり、
    /// 排他の意味が無くなるため、必ずここを通す。
    /// </summary>
    private static string NormalizeGateKey(string projectsFilePath)
    {
        var full = Path.GetFullPath(projectsFilePath);
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    /// <summary>
    /// 「読み込み〜加工〜保存」をひとつの臨界区間として実行する。待ち受けは必ず
    /// <c>await</c>（<see cref="SemaphoreSlim.WaitAsync(CancellationToken)"/>）で行い、
    /// UIスレッドを塞がないようにする（<c>Wait()</c>で同期的に待つとUIが固まる）。
    ///
    /// 【デッドロックを避けるための約束】 <paramref name="action"/> の中から、ゲートを取る
    /// 公開メソッド（<see cref="LoadAsync"/>・<see cref="SaveAsync"/>など）を呼んではいけない。
    /// <see cref="SemaphoreSlim"/> は再入可能ではないため、自分が握っているゲートを自分で
    /// 待ってしまい永久に戻ってこない。臨界区間の中では必ず、ゲートを取らない
    /// <c>*Core</c> 版（<see cref="LoadCoreAsync"/>・<see cref="SaveCoreAsync"/>）を使うこと。
    /// </summary>
    private async Task<T> WithGateAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// projects.json を読み込む。ファイルが存在しない場合や破損している場合は
    /// <see cref="JsonFileStore"/> の共通復旧手順（13.1章）に従い、既定値
    /// （空一覧）から再生成する。
    /// </summary>
    public Task<GraftResult<IReadOnlyList<Project>>> LoadAsync(CancellationToken ct = default)
        => WithGateAsync(() => LoadCoreAsync(ct), ct);

    /// <summary>
    /// <see cref="LoadAsync"/>の実体。<b>ゲートを取らない</b>ため、既に臨界区間の中にいる
    /// 更新系メソッドからはこちらを呼ぶ（<see cref="WithGateAsync"/>のコメント参照）。
    /// </summary>
    private async Task<GraftResult<IReadOnlyList<Project>>> LoadCoreAsync(CancellationToken ct)
    {
        var result = await _store
            .ReadWithRecoveryAsync(_paths.ProjectsFilePath, static () => new ProjectCatalog(), JsonFileStore.DefaultOptions, ct)
            .ConfigureAwait(false);

        // v1.0.7実機不具合対応: 過去のバージョンで拡張表記（\\?\・\\?\UNC\）や、その先頭4文字が
        // 失われて相対パスに見える形（UNC\server\share\...）でRootが永続化されてしまった
        // 既存データを、読み込むたびに正規化して救済する（LongPath.RecoverProjectRoot参照）。
        // 実際に直った場合のみ書き戻し、通常の（既に正しい）projects.jsonへは一切書き込まない。
        var recovered = RecoverCorruptedRoots(result.Value.Projects);
        if (recovered.Changed)
        {
            // ここは既に臨界区間の中なので、ゲートを取り直すSaveAsyncではなくSaveCoreAsyncを呼ぶ
            // （SaveAsyncを呼ぶと自分が握っているゲートを自分で待ってしまいデッドロックする）。
            await SaveCoreAsync(recovered.Projects, ct).ConfigureAwait(false);
        }

        return GraftResult<IReadOnlyList<Project>>.Ok(recovered.Projects, result.Issues);
    }

    /// <summary>
    /// <see cref="LoadAsync"/>が読み込んだ一覧のうち、Rootが化けている（拡張表記のまま、または
    /// 拡張UNC表記の先頭\\?\だけが失われた形）ものを<see cref="LongPath.RecoverProjectRoot"/>で
    /// 復元する。1件でも変わっていればChanged=trueを返す。
    /// </summary>
    private static (IReadOnlyList<Project> Projects, bool Changed) RecoverCorruptedRoots(
        IReadOnlyList<Project> projects)
    {
        var changed = false;
        var result = new List<Project>(projects.Count);
        foreach (var project in projects)
        {
            var recoveredRoot = LongPath.RecoverProjectRoot(project.Root);
            if (!string.Equals(recoveredRoot, project.Root, StringComparison.Ordinal))
            {
                result.Add(project with { Root = recoveredRoot });
                changed = true;
            }
            else
            {
                result.Add(project);
            }
        }
        return (result, changed);
    }

    /// <summary>
    /// projects.json を書き込む。<see cref="Project.IsDisconnected"/> は起動時の検証で
    /// 都度算出する実行時のみの値であるため、保存前に常に false へ戻してから書き出す。
    /// </summary>
    public Task<GraftResult<bool>> SaveAsync(IReadOnlyList<Project> projects, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(projects);
        return WithGateAsync(() => SaveCoreAsync(projects, ct), ct);
    }

    /// <summary>
    /// <see cref="SaveAsync"/>の実体。<b>ゲートを取らない</b>ため、既に臨界区間の中にいる
    /// 更新系メソッドからはこちらを呼ぶ（<see cref="WithGateAsync"/>のコメント参照）。
    /// </summary>
    private async Task<GraftResult<bool>> SaveCoreAsync(IReadOnlyList<Project> projects, CancellationToken ct)
    {
        var persisted = projects.Select(p => p.IsDisconnected ? p with { IsDisconnected = false } : p).ToList();
        var catalog = new ProjectCatalog { Projects = persisted };
        await _store.WriteAsync(_paths.ProjectsFilePath, catalog, JsonFileStore.DefaultOptions, ct).ConfigureAwait(false);
        return GraftResult<bool>.Ok(true);
    }

    /// <summary>
    /// ルートパスから決定的にIDを生成する。正規化（絶対パス化 → 区切りを "/" →
    /// 末尾スラッシュ除去 → 小文字化）した文字列のSHA-256先頭6桁に "p_" を付ける。
    /// フォルダ名を変更してもルートパスが同じであれば同一IDになる。
    /// </summary>
    public static string CreateId(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var normalized = NormalizeRootForHash(root);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"p_{hex[..6]}";
    }

    /// <summary>
    /// フォルダから新規登録する。既に同じルートが登録済みの場合は、そのプロジェクトの
    /// 最終使用日時と接続状態のみ更新して返す（重複登録はしない）。
    /// </summary>
    public async Task<GraftResult<Project>> RegisterAsync(string root, string? name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return GraftResult<Project>.Fail(ErrorCode.E201, "ルートパスが空です。", path: root);
        }

        string fullRoot;
        try
        {
            // v1.0.7実機不具合対応: 拡張表記や、化けたUNC表記（先頭\\?\が失われた形）のまま
            // 渡された場合でも正しい絶対パスへ復元してから絶対パス化する（LongPath.cs参照）。
            fullRoot = Path.GetFullPath(LongPath.RecoverProjectRoot(root));
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return GraftResult<Project>.Fail(ErrorCode.E201, $"不正なパスです: {ex.Message}", path: root);
        }

        // セキュリティ点検（v1.0.15）指摘対応: データ保存先（settings.json・projects.json・
        // back/等が置かれる場所）自身、またはそれを含む（＝データ保存先が配下になる）フォルダを
        // プロジェクトとして登録できてしまうと、.jsonが拡張子ホワイトリストに入っていることも
        // あり projects.json/settings.json 自体がパッチの書き込み対象になりうる
        // （postApplyHooksやupdate.checkUrlを差し替える経路。詳しくはOverlapsDataDirectoryの
        // コメント参照）。実際の書き込み拒否自体はPathGuard.ProtectedDataDirectoryが経路によらず
        // 常に行うが、ここでは「登録できてしまうこと自体」を入口で止め、利用者に理由を伝える。
        // 読み書きの臨界区間（WithGateAsync）に入る前の、ファイルI/Oを伴わない判定のため、
        // ゲートの外で行ってよい。
        if (OverlapsDataDirectory(fullRoot))
        {
            return GraftResult<Project>.Fail(
                ErrorCode.E215,
                "選んだ場所はGraftのデータ保存先（設定・履歴データの保存先）と重なっています。データ保存先そのもの、またはそれを含む・その配下のフォルダはプロジェクトとして登録できません。別のフォルダを選んでください。",
                path: fullRoot);
        }

        // 読み込みから保存までを1つの臨界区間にまとめる。分離していた頃は、10個のフォルダを
        // 並行登録すると10件中2件しかprojects.jsonに残らなかった（後勝ちの全件上書き）。
        return await WithGateAsync(async () =>
        {
            var loaded = await LoadCoreAsync(ct).ConfigureAwait(false);
            var projects = loaded.Value.ToList();
            var project = BuildOrUpdateProject(projects, fullRoot, name);
            await SaveCoreAsync(projects, ct).ConfigureAwait(false);
            return GraftResult<Project>.Ok(project, loaded.Issues);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// プロジェクトペイン改善: 指定プロジェクトの任意のフィールドを書き換える汎用の更新API。
    /// ピン留めの切替・表示名の変更・タグの編集はいずれも「1件を読み込み、書き換えて、
    /// 保存し直す」という同じ形をしているため、個々に専用メソッドを作らずここへ集約する。
    /// <paramref name="mutate"/> はrecordの<c>with</c>式で新しいProjectを組み立てて返すことを
    /// 想定する（Rootの変更でIdまで変える必要がある「場所を変更」だけは、back/配下の履歴フォルダの
    /// 移動が別途必要なため<see cref="RelocateAsync"/>という専用メソッドに分けている）。
    /// </summary>
    /// <remarks>
    /// <paramref name="mutate"/> は臨界区間の中（ゲートを握ったまま）で呼ばれる。したがって
    /// ここへ渡すデリゲートから <c>ProjectStore</c> の公開メソッドを呼んではいけない
    /// （デッドロックする）。現在の呼び出し元はすべて record の <c>with</c> 式だけを行う
    /// 純粋な関数であり、この約束を満たしている。
    /// </remarks>
    public Task<GraftResult<Project>> UpdateAsync(
        string projectId, Func<Project, Project> mutate, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(mutate);

        return WithGateAsync(async () =>
        {
            var loaded = await LoadCoreAsync(ct).ConfigureAwait(false);
            var projects = loaded.Value.ToList();
            var index = projects.FindIndex(p => p.Id == projectId);
            if (index < 0)
            {
                return GraftResult<Project>.Fail(ErrorCode.E201, "プロジェクトが見つかりません", path: projectId);
            }

            var updated = mutate(projects[index]);
            projects[index] = updated;
            await SaveCoreAsync(projects, ct).ConfigureAwait(false);
            return GraftResult<Project>.Ok(updated, loaded.Issues);
        }, ct);
    }

    /// <summary>
    /// プロジェクトペイン改善（利用者からの明示的な要望）: プロジェクトをGraftの一覧
    /// （projects.jsonのエントリ）から削除する。
    ///
    /// 【安全性についての設計判断（必ず守ること）】 ここでは<paramref name="projectId"/>から
    /// 導出できる back/&lt;projectId&gt;/ という「Graft自身が作ったバックアップフォルダ」以外には
    /// 一切触れない。利用者が実際に作業している元のプロジェクトフォルダ（Project.Root）は
    /// このメソッドの引数にすら含まれておらず、参照すらしていない
    /// （projects.jsonからエントリを取り除くだけで、Directory.Delete等のファイルシステム操作は
    /// バックアップフォルダに対してのみ、<paramref name="deleteHistory"/>がtrueのときだけ行う）。
    /// </summary>
    /// <param name="deleteHistory">
    /// trueならback/&lt;projectId&gt;/配下の変更履歴（バックアップ・history.jsonl）も削除する。
    /// falseなら履歴フォルダはそのまま残す（同じフォルダを後で再登録すると、CreateIdがパスから
    /// 決定的に決まるため同じIdになり、履歴が自動的に復活する。<see cref="CreateId"/>参照）。
    /// </param>
    public Task<GraftResult<bool>> RemoveAsync(string projectId, bool deleteHistory, CancellationToken ct = default)
        => RemoveAsync(projectId, deleteHistory, VbaRemoveOptions.KeepAll, trash: null, ct);

    /// <summary>
    /// VBA プロジェクトの削除を含む版（仕様書_VBA連携 4.4）。<paramref name="vba"/> で、ミラーフォルダと
    /// 同期状態をどうするかを選ぶ。Excel 側のモジュールには何もしない。
    /// <para>
    /// 【ミラーは「ごみ箱へ」で、しかも保存先の配下だけ】 ミラーは Excel から Pull し直せば作れるが、
    /// Graft 側だけに残っている未反映の編集を含みうる。完全には消さずごみ箱へ送る。また、利用者が自分で
    /// 選んだ場所（バージョン管理したいフォルダなど）のミラーは、Graft が勝手に消してよい物ではないので、
    /// <c>VbaMirrorsDirectory</c> の配下のときだけ対象にする。
    /// </para>
    /// </summary>
    /// <param name="trash">ミラーを送るごみ箱。null か送れなかったときは、ミラーは残して警告にする。</param>
    public Task<GraftResult<bool>> RemoveAsync(
        string projectId, bool deleteHistory, VbaRemoveOptions vba, ITrashService? trash, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(vba);

        return WithGateAsync(async () =>
        {
            var loaded = await LoadCoreAsync(ct).ConfigureAwait(false);

            // 【保存が止められている状態では、成功にしない】 projects.json を読めなかった（他のアプリが開いている等）と、
            // JsonFileStore は中身が不明なファイルを既定値で潰さないよう、書き込みを黙って何もせずに戻る
            // （IsWriteProtected）。ここで先へ進むと、登録を外せていないのに「削除しました」と返してしまい、
            // 利用者には「削除したのに一覧に残る」と見える。
            // 保存の前に問い合わせて止めるのは、履歴・ミラーの後始末（消せば戻らない物）へ進む前に確実に引き返すため。
            // 保存の後の読み直し（下の確認）だけでも検知はできるが、そちらは「ほかの理由で書けなかった」場合の保険。
            // なお読めなかったときの loaded.Value は既定値（空）なので、この検査を index の検索より前に置かないと、
            // 「プロジェクトが見つかりません」（E201）という実情と違う理由で返ってしまう。
            if (_store.IsWriteProtected(_paths.ProjectsFilePath))
            {
                return GraftResult<bool>.Fail(
                    ErrorCode.E402,
                    "プロジェクトの一覧（projects.json）を読み取れないため、削除を中止しました。他のアプリがファイルを開いていないか確かめてから、もう一度お試しください。",
                    path: _paths.ProjectsFilePath);
            }

            var projects = loaded.Value.ToList();
            var index = projects.FindIndex(p => p.Id == projectId);
            if (index < 0)
            {
                return GraftResult<bool>.Fail(ErrorCode.E201, "プロジェクトが見つかりません", path: projectId);
            }

            var removed = projects[index];
            // 同じ Id の項目が重ねて入っていても、すべて外す。1件だけ外すと、残った重複が一覧に出続けて
            // 「削除したのに一覧に残る」ように見える（Id は Root から決まるので、同じ Id は同じ場所の登録）。
            projects.RemoveAll(p => p.Id == projectId);
            await SaveCoreAsync(projects, ct).ConfigureAwait(false);

            // 【保存の直後に読み直して、本当に外れたかを確かめる】 利用者の実機では「削除したのに一覧に残る」が再現するのに、
            // ヘッドレスのテストでは再現せず、どこで止まっているのか分からなかった。保存が「成功した」のに実体へ
            // 反映されていない経路（読み取り失敗の保護、他のアプリによる書き換え、書き込みの取りこぼしなど）を、
            // 呼び出し側が成功として扱わないよう、ここで実体を見て失敗にする。ゲートの中なので、確認の最中に
            // 別の更新が割り込んで結果が変わることはない。履歴・ミラーの後始末より前に確かめるのは、
            // 登録が残っているのに履歴やミラーだけ消えた、という中途半端な状態を作らないため。
            var verified = await LoadCoreAsync(ct).ConfigureAwait(false);
            if (_store.IsWriteProtected(_paths.ProjectsFilePath) || verified.Value.Any(p => p.Id == projectId))
            {
                return GraftResult<bool>.Fail(
                    ErrorCode.E402,
                    "プロジェクトの登録を外す保存を行いましたが、保存後の確認で登録が残っていました。履歴と Graft のファイルには何もしていません。",
                    path: _paths.ProjectsFilePath);
            }

            var issues = new List<GraftIssue>(loaded.Issues);
            if (removed.Vba is not null) RemoveVbaArtifacts(removed, vba, trash, issues);
            if (deleteHistory)
            {
                // 履歴フォルダの削除もゲートの中で行う。back/<projectId>/ は
                // RelocateAsyncのDirectory.Moveとも競合しうるため、projects.jsonの更新と
                // 同じ臨界区間に含めて「一覧から消えたのにフォルダだけ移動していた」といった
                // 中途半端な状態を作らないようにする。
                var backupDir = _paths.GetProjectBackupDirectory(projectId);
                TryDeleteDirectory(backupDir, issues);
            }

            return GraftResult<bool>.Ok(true, issues);
        }, ct);
    }

    /// <summary>
    /// プロジェクトの登録は残したまま、変更履歴だけを削除する（<c>back/&lt;projectId&gt;/</c> を、
    /// 中の <c>history.jsonl</c> ごと消す）。
    ///
    /// 【触れるのは back/&lt;projectId&gt;/ だけ】 <see cref="RemoveAsync"/> と同じく、利用者の作業フォルダ
    /// （<see cref="Project.Root"/>）には一切触れない。VBA プロジェクトでも、同期状態（<c>vba-sync</c>）・
    /// 控え（<c>.rescue</c>・<c>.workbooks</c>）・ミラーは消さない。同期状態は衝突の判定と「未反映」の計算の
    /// 基準そのもので、履歴とは別の物だから（控えは Excel 側の控えの画面で個別に消せる）。
    ///
    /// 【NextRevision は戻さない】 履歴を消したあとも、次の適用は r43 の次の r44 から始まる。番号を再利用すると、
    /// 前の r43 を覚えている物（コンテキスト収集の差分モードの基準など）と食い違うため。履歴が空になると
    /// 実体の最大番号は 0 に戻るが、払い出しは projects.json の nextRevision と実体の最大番号+1 の大きい方
    /// （<see cref="RevisionNumbering"/>）なので、nextRevision が残っていれば番号は続く。projects.json は書き換えない。
    ///
    /// 【消し方は世代整理と同じ】 <paramref name="useRecycleBin"/> がオンで <paramref name="trash"/> が使えるときは
    /// ごみ箱へ送る（<c>RevisionStore.EnforceRetentionAsync</c> と同じ。送れなかったときは通常削除へ落とさず、
    /// 失敗として知らせる）。オフ、またはごみ箱が使えない環境では通常削除する。
    /// 他の更新（適用の番号の払い出しなど）とは同じゲートで直列にし、削除の最中に履歴フォルダへ書かれないようにする。
    /// </summary>
    public Task<GraftResult<bool>> ClearHistoryAsync(
        string projectId, bool useRecycleBin, ITrashService? trash, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);

        return WithGateAsync(async () =>
        {
            var loaded = await LoadCoreAsync(ct).ConfigureAwait(false);
            if (loaded.Value.All(p => p.Id != projectId))
            {
                return GraftResult<bool>.Fail(ErrorCode.E201, "プロジェクトが見つかりません", path: projectId);
            }

            var issues = new List<GraftIssue>(loaded.Issues);
            var backupDir = _paths.GetProjectBackupDirectory(projectId);
            TryDeleteDirectory(
                backupDir, issues, useRecycleBin, trash,
                "変更履歴を削除できませんでした。履歴はそのまま残っています。");
            return GraftResult<bool>.Ok(true, issues);
        }, ct);
    }

    /// <summary>
    /// VBA プロジェクトの削除時の後始末（同期状態・控えのフォルダ・ミラー）。失敗しても例外は投げず、
    /// 警告として積む（登録の削除自体は済んでいるため。仕様書16章の方針）。
    /// </summary>
    private void RemoveVbaArtifacts(Project removed, VbaRemoveOptions vba, ITrashService? trash, List<GraftIssue> issues)
    {
        if (vba.DeleteSyncState)
        {
            try
            {
                // 控え（.rescue）は残す。Excel 側から失われた本文を含みうるので、同期基準を消しても
                // 利用者が救出できるようにしておく（VbaSyncStateStore.Delete と同じ判断）。
                new VbaSyncStateStore(_paths).Delete(removed.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(GraftIssue.Of(
                    ErrorCode.E402,
                    $"同期状態ファイルの削除に失敗しました。プロジェクトの登録は削除済みです。{ExceptionMessages.Describe(ex)}",
                    path: _paths.GetVbaSyncFilePath(removed.Id),
                    severity: Severity.Warning));
            }
        }

        if (!vba.DeleteMirror) return;

        // 保存先の vba-mirrors 配下だけ。利用者が選んだ場所のミラーは消さない。
        if (!IsUnderMirrorsDirectory(removed.Root)) return;

        if (!Directory.Exists(removed.Root)) return;
        if (trash is null || !trash.Send(removed.Root))
        {
            issues.Add(GraftIssue.Of(
                ErrorCode.E402,
                $"Graft のファイルのフォルダ（{removed.Root}）をごみ箱へ送れませんでした。フォルダは残してあります。",
                path: removed.Root,
                severity: Severity.Warning));
        }
    }

    /// <summary>ルートがデータ保存先の <c>vba-mirrors</c> の配下か。</summary>
    public bool IsUnderMirrorsDirectory(string root)
        => VbaMirrorFolderName.RelocateRoot(root, _paths.VbaMirrorsDirectory, _paths.VbaMirrorsDirectory) is not null;

    /// <summary>
    /// プロジェクトペイン改善（利用者からの明示的な要望）: フォルダの移動・リネームで
    /// <see cref="Project.IsDisconnected"/> になったプロジェクトを、登録し直すのではなく
    /// 同じプロジェクトのまま新しい場所へ結び付け直す。
    ///
    /// 【Idが変わる問題への対応】 <see cref="CreateId"/> はRootパスから決定的に算出するため、
    /// Rootを変えるとId自体も変わる。back/&lt;projectId&gt;/ 配下の履歴はIdをキーに保存されている
    /// （<see cref="Graft.Infra.AppPaths.GetProjectBackupDirectory"/>・<see cref="Graft.Core.RevisionIndex"/>
    /// 参照）ため、Idだけ変えて履歴フォルダを放置すると「新しいIdの履歴フォルダが存在しない
    /// ＝復元不可なプロジェクト」に見えてしまう。これを避けるため、Idが変わる場合は
    /// back/&lt;旧Id&gt;/ を back/&lt;新Id&gt;/ へ丸ごと移動し、履歴が旧Idに取り残されないようにする
    /// （新規登録＝別プロジェクト扱いになり履歴が切り離される、という元の不具合の解消が目的）。
    /// </summary>
    public async Task<GraftResult<Project>> RelocateAsync(string projectId, string newRoot, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);

        if (string.IsNullOrWhiteSpace(newRoot))
        {
            return GraftResult<Project>.Fail(ErrorCode.E201, "新しい場所が指定されていません。", path: newRoot);
        }

        string fullRoot;
        try
        {
            // v1.0.7実機不具合対応: RegisterAsyncと同様、拡張表記・化けたUNC表記を先に復元する。
            fullRoot = Path.GetFullPath(LongPath.RecoverProjectRoot(newRoot));
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return GraftResult<Project>.Fail(ErrorCode.E201, $"不正なパスです: {ex.Message}", path: newRoot);
        }

        if (!Directory.Exists(fullRoot))
        {
            return GraftResult<Project>.Fail(ErrorCode.E201, "指定したフォルダが見つかりません。", path: fullRoot);
        }

        // セキュリティ点検（v1.0.15）指摘対応: RegisterAsyncと同じ理由でRelocateAsync側にも同じ
        // 検査を入れる（「場所を変更」で後からデータ保存先と重なる場所へ移せてしまうと、
        // 登録時チェックだけでは防げないため）。RegisterAsyncと同じくファイルI/Oを伴わない
        // 判定のため、臨界区間（WithGateAsync）の外で行ってよい。
        if (OverlapsDataDirectory(fullRoot))
        {
            return GraftResult<Project>.Fail(
                ErrorCode.E215,
                "選んだ場所はGraftのデータ保存先（設定・履歴データの保存先）と重なっています。データ保存先そのもの、またはそれを含む・その配下のフォルダはプロジェクトとして登録できません。別のフォルダを選んでください。",
                path: fullRoot);
        }

        // 重複チェック・履歴フォルダの移動・projects.jsonの書き換えをまとめて臨界区間に入れる。
        // ここを分離すると、重複チェックを通った直後に別の操作が同じIdを登録し、
        // back/<新Id>/ の移動先が既に存在する（＝履歴が旧Idに取り残される）状況を作れてしまう。
        return await WithGateAsync(async () =>
        {
            var loaded = await LoadCoreAsync(ct).ConfigureAwait(false);
            var projects = loaded.Value.ToList();
            var index = projects.FindIndex(p => p.Id == projectId);
            if (index < 0)
            {
                return GraftResult<Project>.Fail(ErrorCode.E201, "プロジェクトが見つかりません", path: projectId);
            }

            var newId = CreateId(fullRoot);
            // 選んだフォルダが既に別プロジェクトとして登録されている場合は重複登録にしない
            // （選んだフォルダ＝自分自身の現在のRootを選び直しただけの場合はnewId==projectIdになり、
            // この条件には該当しない）。
            if (newId != projectId && projects.Any(p => p.Id == newId))
            {
                return GraftResult<Project>.Fail(ErrorCode.E209, "選んだフォルダは既に別のプロジェクトとして登録されています。", path: fullRoot);
            }

            var issues = new List<GraftIssue>(loaded.Issues);
            if (newId != projectId)
            {
                MoveBackupDirectory(projectId, newId, issues);
                MoveVbaSyncState(projectId, newId, issues);
            }

            var updated = projects[index] with
            {
                Id = newId,
                Root = fullRoot,
                LastUsedAt = DateTimeOffset.Now,
                IsDisconnected = false,
            };
            projects[index] = updated;
            await SaveCoreAsync(projects, ct).ConfigureAwait(false);
            return GraftResult<Project>.Ok(updated, issues);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// back/&lt;fromId&gt;/ を back/&lt;toId&gt;/ へ移動する。移動先が既に存在する場合
    /// （理論上は起こらないはずだが、念のため）は安全側に倒して移動をせず、履歴が旧Idの
    /// フォルダに残ったままであることを警告として伝える（例外にはしない。仕様書16章の方針）。
    /// </summary>
    private void MoveBackupDirectory(string fromId, string toId, List<GraftIssue> issues)
    {
        var oldDir = _paths.GetProjectBackupDirectory(fromId);
        if (!Directory.Exists(oldDir))
        {
            return; // 移動対象の履歴が無い（まだ一度も適用していない等）。何もしなくてよい。
        }

        var newDir = _paths.GetProjectBackupDirectory(toId);
        if (Directory.Exists(newDir))
        {
            issues.Add(GraftIssue.Of(
                ErrorCode.E402,
                $"移動先の履歴フォルダ（{newDir}）が既に存在するため、履歴フォルダ（{oldDir}）は移動しませんでした。手動でご確認ください。",
                path: oldDir,
                severity: Severity.Warning));
            return;
        }

        try
        {
            Directory.Move(oldDir, newDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(GraftIssue.Of(
                ErrorCode.E402,
                $"変更履歴フォルダの移動に失敗しました。履歴は元の場所（{oldDir}）に残っています。{ExceptionMessages.Describe(ex)}",
                path: oldDir,
                severity: Severity.Warning));
        }
    }

    /// <summary>
    /// <c>vba-sync/&lt;旧Id&gt;.json</c>（と控えのフォルダ）を新しい Id へ付け替える（仕様書_VBA連携 4.4）。
    /// Id は Root から導くので Root の変更で変わり、付け替えないと同期基準が旧 Id に取り残されて、
    /// 次の同期が「基準なし」からのやり直し（初回の食い違い＝衝突）になる。履歴フォルダの移動
    /// （<see cref="MoveBackupDirectory"/>）と同じ扱いで、失敗しても例外にはせず警告にとどめる。
    /// VBA でないプロジェクトには該当のファイルが無いので何も起きない。
    /// </summary>
    private void MoveVbaSyncState(string fromId, string toId, List<GraftIssue> issues)
    {
        try
        {
            new VbaSyncStateStore(_paths).Move(fromId, toId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(GraftIssue.Of(
                ErrorCode.E402,
                $"同期状態ファイルの移動に失敗しました。{ExceptionMessages.Describe(ex)}",
                path: _paths.GetVbaSyncFilePath(fromId),
                severity: Severity.Warning));
        }
    }

    /// <summary>
    /// back/&lt;projectId&gt;/ を再帰削除する。存在しない場合は何もしない。失敗しても例外は
    /// 投げず、Warningとして issues へ積むだけにとどめる（仕様書16章「例外を投げず穏当に扱う」）。
    /// プロジェクトの削除（<see cref="RemoveAsync"/>）と履歴だけの削除（<see cref="ClearHistoryAsync"/>）が共有する。
    /// </summary>
    /// <param name="useRecycleBin">
    /// true で <paramref name="trash"/> が使えるときは、ごみ箱へ送る。送れなかったときは通常削除へ落とさず失敗にする
    /// （世代整理 <c>RevisionStore</c> と同じ。ごみ箱を選んだ利用者に、黙って完全削除をしないため）。
    /// </param>
    /// <param name="failureMessage">失敗したときの知らせの文（呼び出しごとに「何が済んでいるか」が違うので、呼び出し側が決める）。</param>
    private static void TryDeleteDirectory(
        string directory, List<GraftIssue> issues, bool useRecycleBin = false, ITrashService? trash = null,
        string failureMessage = "変更履歴フォルダの削除に失敗しました。プロジェクトの登録は削除済みです。")
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            if (useRecycleBin && trash is { IsSupported: true })
            {
                if (!trash.Send(directory))
                {
                    issues.Add(GraftIssue.Of(
                        ErrorCode.E402, failureMessage + "ごみ箱へ送れませんでした。", path: directory, severity: Severity.Warning));
                }

                return;
            }

            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(GraftIssue.Of(
                ErrorCode.E402,
                $"{failureMessage}{ExceptionMessages.Describe(ex)}",
                path: directory,
                severity: Severity.Warning));
        }
    }

    /// <summary>
    /// 起動時の検証。ルートフォルダが存在しないプロジェクトは削除せず
    /// <see cref="Project.IsDisconnected"/> を立てるだけにとどめる（仕様書3.2）。
    /// </summary>
    public Task<GraftResult<IReadOnlyList<Project>>> ValidateAsync(
        IReadOnlyList<Project> projects, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(projects);
        var validated = new List<Project>(projects.Count);
        var issues = new List<GraftIssue>();

        foreach (var project in projects)
        {
            ct.ThrowIfCancellationRequested();
            var exists = Directory.Exists(project.Root);
            validated.Add(project with { IsDisconnected = !exists });
            if (!exists)
            {
                // 実機不具合対応（表示文言）:
                // 1. 以前はE404（設定・履歴データの破損）を使っており、フォルダを移動しただけで
                //    「設定・履歴データの破損」「退避のうえ再生成しました」と告げていた。何も
                //    壊れていないのに設定や履歴が失われたと誤解させるため、専用のE213へ分けた
                //    （判断の経緯はErrorCode.E213の宣言側コメント参照）。
                // 2. detailにもRootを書いていたため、GraftIssue.ToDisplayTextがPathを
                //    「（…）」として前置した結果、同じ長いパスが1行に2回出て読みづらかった
                //    （「E213 …（/path/to/x）：プロジェクト「x」のルート（/path/to/x）が…」）。
                //    パスはPath側だけに任せ、detailからは外す。
                // 3. 起動時レポート（StartupReport）が画面に出すのは GraftIssue.ToDisplayText、
                //    すなわち「コード＋要約＋パス＋detail」だけで、ErrorCatalogの対処文は
                //    「詳細をコピー」の中にしか入らない。つまり detail に書かない限り
                //    「次に何をすればよいか」は画面に出ない。実画面で確認したうえで、
                //    対処をdetailへ持たせている（要約と同じ文を繰り返さないのもこのため）。
                issues.Add(GraftIssue.Of(
                    ErrorCode.E213,
                    detail: $"プロジェクト「{project.DisplayName}」。移動した場合は、プロジェクトペインで右クリック→「場所を変更」から選び直してください。ネットワークドライブの場合は接続を確認してください。",
                    path: project.Root,
                    severity: Severity.Warning));
            }
        }

        return Task.FromResult(GraftResult<IReadOnlyList<Project>>.Ok(validated, issues));
    }

    /// <summary>
    /// 不具合3対応 + 要望対応（ピン留め順）: ピン留めを先頭に、ピン留め済み同士は
    /// <see cref="Project.PinnedAt"/>（無ければ<see cref="EffectivePinnedAt"/>参照）の昇順
    /// （先にピン留めしたものが上）で並べる。ピン留めしていないプロジェクトは、パッチを最後に
    /// 適用した日時（<see cref="Project.LastAppliedAt"/>、無ければ<see cref="EffectiveLastAppliedAt"/>
    /// 参照）の降順で並べ、一度も適用していないプロジェクトは常に最下部へ送る（仕様書3.2）。
    /// 上位9件が数字キーショートカットの割り当て対象になる。
    ///
    /// タイになった場合の順序: LINQのOrderBy/ThenByは安定ソートのため、並べ替えキーが等しい
    /// プロジェクト同士は<paramref name="projects"/>に渡された順序をそのまま保つ。呼び出し元は
    /// 通常projects.json内の並び（新規登録時は末尾に追記される、すなわち登録順）をそのまま渡すため、
    /// 「毎回入れ替わらない」という要件を追加のキー無しに満たせる。ピン留め済みで
    /// <see cref="Project.PinnedAt"/>が無い（旧形式projects.jsonからの移行）プロジェクト同士がタイに
    /// なった場合も、その次のキーであるEffectiveLastAppliedAtの降順で決着するため、こちらも
    /// 読み込みのたびに順序が入れ替わることはない。
    /// </summary>
    public static IReadOnlyList<Project> Sort(IEnumerable<Project> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        return projects
            .OrderByDescending(p => p.Pinned)
            .ThenBy(p => EffectivePinnedAt(p) ?? DateTimeOffset.MaxValue)
            .ThenByDescending(p => EffectiveLastAppliedAt(p).HasValue)
            .ThenByDescending(p => EffectiveLastAppliedAt(p) ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>
    /// 並べ替え用の実効的な「ピン留めした日時」。<see cref="Project.PinnedAt"/>があればそれを使い、
    /// 無くても<see cref="Project.Pinned"/>がtrueなら（＝旧形式projects.jsonからの移行）
    /// <c>DateTimeOffset.MinValue</c>（最も古い扱い）を代用する。ピン留めしていない場合はnullの
    /// ままとする（詳しい理由は<see cref="Project.PinnedAt"/>参照）。
    /// </summary>
    private static DateTimeOffset? EffectivePinnedAt(Project project)
        => project.PinnedAt ?? (project.Pinned ? DateTimeOffset.MinValue : null);

    /// <summary>
    /// 並べ替え用の実効的な「最後に適用した日時」。<see cref="Project.LastAppliedAt"/>が
    /// あればそれを使い、無ければ<see cref="Project.NextRevision"/>が1より大きい場合
    /// （＝旧形式projects.jsonからの移行など、過去に適用を試みたことがある）に限り
    /// <see cref="Project.LastUsedAt"/>を代用する。新規登録直後（NextRevision=1）は代用せずnullの
    /// ままとし、常に最下部に並ぶようにする（詳しい理由は<see cref="Project.LastAppliedAt"/>参照）。
    /// </summary>
    private static DateTimeOffset? EffectiveLastAppliedAt(Project project)
        => project.LastAppliedAt ?? (project.NextRevision > 1 ? project.LastUsedAt : null);

    /// <summary>
    /// 不具合3対応: 指定プロジェクトの<see cref="Project.LastAppliedAt"/>を現在時刻へ更新して
    /// 永続化する。「パッチの適用が成功しリビジョンが記録された」「『ここまで戻す』が成功し
    /// 新規リビジョンが記録された」「『このリビジョンを取り消す』（単発復元）が成功した」の
    /// 3箇所（呼び出し元）から呼ばれるが、更新ロジック自体（何を・どう書き換えるか）は
    /// このメソッド1箇所に集約している。単発復元はリビジョンを新規に記録しないが、実際に
    /// プロジェクトのファイルを書き換える＝そのプロジェクトを触った操作であるため対象に含めた
    /// （判断の詳細はHistoryPaneViewModel.csのコメント参照）。
    /// 対象プロジェクトが見つからない場合は何もせず失敗を返す（呼び出し元は既に適用/復元
    /// そのものは成功しているため、ここでの失敗はログのみに留め、利用者へは伝えない想定）。
    /// </summary>
    public Task<GraftResult<bool>> MarkAppliedAsync(
        string projectId, DateTimeOffset appliedAt, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);

        return WithGateAsync(async () =>
        {
            var loaded = await LoadCoreAsync(ct).ConfigureAwait(false);
            var projects = loaded.Value.ToList();
            var index = projects.FindIndex(p => p.Id == projectId);
            if (index < 0)
            {
                return GraftResult<bool>.Fail(ErrorCode.E201, "プロジェクトが見つかりません", path: projectId);
            }

            projects[index] = projects[index] with { LastAppliedAt = appliedAt };
            await SaveCoreAsync(projects, ct).ConfigureAwait(false);
            return GraftResult<bool>.Ok(true, loaded.Issues);
        }, ct);
    }

    /// <summary>
    /// nextRevision を実体（back/ 配下）の最大リビジョン+1へ補正する（仕様書13.1）。
    /// 既に十分大きい場合は何もしない。実体の最大値は <c>RevisionStore</c> 側から渡す。
    /// </summary>
    public static Project ReconcileRevision(Project project, int actualMaxRevision)
    {
        ArgumentNullException.ThrowIfNull(project);
        var minimumNext = actualMaxRevision + 1;
        return project.NextRevision < minimumNext ? project with { NextRevision = minimumNext } : project;
    }

    /// <summary>
    /// 不具合2対応: 指定プロジェクトの nextRevision を1つ進めてprojects.jsonへ永続化し、
    /// 消費前の値（今回の適用で実際に使う番号）を返す。
    ///
    /// 呼び出しタイミング: 適用（ApplyEngine.ApplyAsync）を試みた直後に、成功・失敗を問わず
    /// 呼ぶ想定（仕様書6章）。BackupManager.BeginAsyncはctx.Revisionの番号でバックアップ
    /// フォルダを先に作成するため、二重適用検知・fatalな検証エラーによる早期リターンを除き、
    /// 適用が失敗してもディスク上には既にその番号のフォルダが作られている場合がある
    /// （RollbackAsyncはファイル内容を元に戻すだけでフォルダ自体は削除しない。6.3の
    /// 中断復帰検出が次回起動時にこのフォルダを拾えるようにするための挙動）。
    /// ここで番号を消費せずに同じ番号で再適用すると、同一リビジョン番号のフォルダが
    /// タイムスタンプ違いでもう1つ作られてしまい、世代管理・履歴一覧が
    /// 一方のフォルダを見失う実害がある。そのため失敗時も一律に番号を進める設計とし、
    /// 早期リターン（フォルダが作られない場合）で番号が1つ「無駄」になることは許容する
    /// （13.1「フォルダが後で削除されても番号を再利用しない」と同じ、欠番を許容する方針）。
    ///
    /// 複数プロジェクトの独立性: projectId で該当プロジェクトのみを更新するため、
    /// 他プロジェクトのnextRevisionには影響しない。
    ///
    /// 対象プロジェクトが見つからない場合（並行してプロジェクトが削除された等）は
    /// 何もせず、渡されたプロジェクトの現在値をそのまま返す。
    /// </summary>
    public Task<GraftResult<int>> ConsumeNextRevisionAsync(string projectId, CancellationToken ct = default)
        => ConsumeNextRevisionAsync(projectId, minimumRevision: 0, ct);

    /// <summary>
    /// <see cref="ConsumeNextRevisionAsync(string, CancellationToken)"/>の「下限つき」版。
    /// 払い出す番号を <c>max(projects.jsonのnextRevision, <paramref name="minimumRevision"/>)</c> にし、
    /// nextRevision はその次の値へ進める。
    ///
    /// 【なぜ下限が要るか】 projects.jsonのnextRevisionは、過去にコンテキスト収集画面の保存が
    /// 古いスナップショットで丸ごと上書きした実機不具合のように、実体（back/配下）より小さく
    /// 戻ってしまうことがありうる。その値をそのまま払い出すと、既に存在するバックアップフォルダと
    /// 同じ番号になり、タイムスタンプ違いの同番号フォルダが2つできる（履歴一覧は番号ごとに1件へ
    /// まとめるため片方が見えなくなる）。呼び出し元が実体の最大番号+1
    /// （<see cref="Graft.Core.RevisionStore.DetectMaxRevisionAsync"/>）を下限として渡せば、
    /// nextRevisionが戻っていても払い出す番号は既存のどのフォルダとも重ならず、しかも
    /// 払い出し後のnextRevisionは「払い出した番号+1」になるので、記録される番号と
    /// 実際に使った番号は食い違わない。下限が0以下（または nextRevision 以下）なら
    /// 従来どおりの動作になる。
    /// </summary>
    public Task<GraftResult<int>> ConsumeNextRevisionAsync(
        string projectId, int minimumRevision, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);

        // 番号の払い出しは、このクラスの中で最も競合に弱い操作。読み書きを分離していた頃は
        // 20並行で呼ぶと20件すべてが同じ 1 を返した（nextRevisionは21ではなく2）。
        // 「読み取り→+1→保存」をゲートの中で不可分に行うことで、番号が重複しないことを保証する。
        return WithGateAsync(async () =>
        {
            var loaded = await LoadCoreAsync(ct).ConfigureAwait(false);
            var projects = loaded.Value.ToList();
            var index = projects.FindIndex(p => p.Id == projectId);
            if (index < 0)
            {
                return GraftResult<int>.Fail(ErrorCode.E201, "プロジェクトが見つかりません", path: projectId);
            }

            var consumed = Math.Max(projects[index].NextRevision, minimumRevision);
            projects[index] = projects[index] with { NextRevision = consumed + 1 };
            await SaveCoreAsync(projects, ct).ConfigureAwait(false);
            return GraftResult<int>.Ok(consumed, loaded.Issues);
        }, ct);
    }

    /// <summary>
    /// 不具合対応: <see cref="ConsumeNextRevisionAsync"/> で消費したものの、結局リビジョンとして
    /// 記録しなかった番号（例: 「ここまで戻す」で変更が1件も無く、空リビジョン抑止が働いた場合）を
    /// 安全に返却する。呼び出し元が消費した <paramref name="revision"/> を再び nextRevision へ戻し、
    /// 次回の消費で同じ番号が使われるようにすることで、履歴の欠番（r7 → r9 のように見える見た目）を防ぐ。
    ///
    /// 安全条件（<c>NextRevision == revision + 1</c> のときだけ返却する）について:
    /// 消費してから返却するまでの間に、同じプロジェクトへの別の操作（並行するもう1つの
    /// ConsumeNextRevisionAsync呼び出しや、通常の適用など）が既にnextRevisionを進めていた場合、
    /// ここで無条件に revision を書き戻すと、次にConsumeNextRevisionAsyncが返す番号が
    /// その別操作が既に使い始めている番号と重複してしまう。番号が重複すると、
    /// back/{projectId}/配下のバックアップフォルダが同一番号でタイムスタンプ違いに2つ作られ、
    /// 履歴一覧・世代管理が一方のフォルダを見失う実害につながる
    /// （<see cref="ConsumeNextRevisionAsync"/>のコメントで説明している「番号を消費せずに
    /// 同じ番号で再適用してはいけない」理由と同じ種類の衝突）。
    /// そのため、「自分が消費した番号がまだ他の誰にも使われていない
    /// （nextRevisionがちょうど1つだけ進んだ状態のまま）」ことを確認できたときに限り、
    /// 安全に巻き戻す。既に他の操作が番号を進めていた場合は、欠番を許容してここでは何もしない
    /// （13.1「フォルダが後で削除されても番号を再利用しない」と同じ、欠番を許容する既存方針に合わせる）。
    ///
    /// 戻り値: 実際に巻き戻せた場合は true、安全条件を満たさず何もしなかった場合は false を返す
    /// （どちらも失敗ではないため IsSuccess=true）。対象プロジェクトが見つからない場合のみ失敗を返す。
    /// </summary>
    public Task<GraftResult<bool>> ReleaseRevisionAsync(string projectId, int revision, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);

        // 安全条件（NextRevision == revision + 1）の判定と書き戻しは、間に他の操作が
        // 割り込むと意味を失う。判定から保存までをゲートの中で不可分に行う。
        return WithGateAsync(async () =>
        {
            var loaded = await LoadCoreAsync(ct).ConfigureAwait(false);
            var projects = loaded.Value.ToList();
            var index = projects.FindIndex(p => p.Id == projectId);
            if (index < 0)
            {
                return GraftResult<bool>.Fail(ErrorCode.E201, "プロジェクトが見つかりません", path: projectId);
            }

            if (projects[index].NextRevision != revision + 1)
            {
                // 既に他の操作がnextRevisionを進めている（＝revision+1から動いている）ため、
                // ここで戻すと番号の重複を招く。何もせず、返却しなかったことをfalseで伝える。
                return GraftResult<bool>.Ok(false, loaded.Issues);
            }

            projects[index] = projects[index] with { NextRevision = revision };
            await SaveCoreAsync(projects, ct).ConfigureAwait(false);
            return GraftResult<bool>.Ok(true, loaded.Issues);
        }, ct);
    }

    private static Project BuildOrUpdateProject(List<Project> projects, string fullRoot, string? name)
    {
        var id = CreateId(fullRoot);
        var isDisconnected = !Directory.Exists(fullRoot);
        var now = DateTimeOffset.Now;
        var index = projects.FindIndex(p => p.Id == id);

        if (index >= 0)
        {
            var updated = projects[index] with { Root = fullRoot, LastUsedAt = now, IsDisconnected = isDisconnected };
            projects[index] = updated;
            return updated;
        }

        var created = new Project
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(name) ? DeriveDefaultName(fullRoot) : name,
            Root = fullRoot,
            LastUsedAt = now,
            NextRevision = 1,
            IsDisconnected = isDisconnected,
        };
        projects.Add(created);
        return created;
    }

    private static string DeriveDefaultName(string fullRoot)
    {
        var trimmed = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    private static string NormalizeRootForHash(string root)
    {
        var full = Path.GetFullPath(root);
        var withSlashes = full.Replace('\\', '/');
        var trimmed = withSlashes.Length > 1 ? withSlashes.TrimEnd('/') : withSlashes;

        // 仕様書v2.1 3章: パスの比較規則はプラットフォームへ委ねる。Windowsは大文字小文字を
        // 無視するため小文字へ正規化し、区別するLinuxではそのまま使う。ここで一律に
        // 小文字化すると、Linuxで大文字小文字だけが異なる別フォルダが同一プロジェクトIDになる。
        return OperatingSystem.IsWindows() ? trimmed.ToLowerInvariant() : trimmed;
    }

    /// <summary>
    /// セキュリティ点検（v1.0.15）指摘対応: <paramref name="fullRoot"/>を登録すると、
    /// データ保存先（<see cref="AppPaths.BaseDirectory"/>。settings.json・projects.json等が
    /// 直下に置かれる場所）自身がそのプロジェクトの書き込み対象に入ってしまうかどうか。
    /// <para>
    /// 危険なのは<paramref name="fullRoot"/>が<see cref="AppPaths.BaseDirectory"/>と同じか、
    /// その祖先（親・祖先フォルダ）である場合だけである——settings.json等はデータ保存先の
    /// 直下にあるため、プロジェクトルートがデータ保存先かその祖先でない限り、
    /// <see cref="Core.PathGuard"/>の「ルート外へ出られない」制約（上位ディレクトリ参照
    /// <c>..</c>の禁止・ルート内判定）に阻まれてそもそも到達できない。
    /// </para>
    /// <para>
    /// 【逆方向（fullRootがデータ保存先の配下にあるだけのケース）は拒否しない】
    /// 例えばポータブル運用でexeフォルダ（＝データ保存先）の直下に作業用サブフォルダを
    /// 作ってプロジェクト登録するのは、settings.json等（データ保存先の直下・そのサブフォルダの
    /// 外）へ<see cref="Core.PathGuard"/>経由で到達できない以上、安全な構成であり拒否すべきでない。
    /// 実際にこの逆方向まで拒否する実装を一度入れたところ、既存の単体テスト
    /// （<c>OnboardingProjectRegistrationTests</c>。データ保存先直下にサンプルプロジェクトを
    /// 作る構成）が壊れることで発覚した（実測）ため、この一方向だけに絞っている。
    /// 判定基準は<see cref="Infra.EnvironmentSummaryLogger"/>の<c>PathsEqual</c>
    /// （設定画面のデータ保存先切り替えと同じ判定基準）と同じ流儀（フルパス化・末尾区切り除去の
    /// うえ、Windowsのみ大文字小文字を無視）に揃えている。
    /// </para>
    /// </summary>
    private bool OverlapsDataDirectory(string fullRoot)
    {
        try
        {
            var fullA = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullRoot));
            var fullB = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.BaseDirectory));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            if (string.Equals(fullA, fullB, comparison)) return true;
            return fullB.StartsWith(fullA + Path.DirectorySeparatorChar, comparison); // データ保存先がfullRootの配下＝fullRootが祖先
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>
/// VBA プロジェクトを一覧から外すときの、ミラーと同期状態の扱い（仕様書_VBA連携 4.4）。
/// 「登録だけ外す」（<see cref="KeepAll"/>）なら、同じブックを後で再追加すると同じフォルダ・同じ Id になり、
/// 三方比較で続けられる。
/// </summary>
/// <param name="DeleteSyncState">同期状態ファイルを削除するか（控えのフォルダは残す）。</param>
/// <param name="DeleteMirror">ミラーフォルダをごみ箱へ送るか。保存先の vba-mirrors 配下のときだけ効く。</param>
public sealed record VbaRemoveOptions(bool DeleteSyncState, bool DeleteMirror)
{
    /// <summary>登録だけ外す（ミラーも同期状態も残す）。</summary>
    public static readonly VbaRemoveOptions KeepAll = new(false, false);
}
