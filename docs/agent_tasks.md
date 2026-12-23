# DirSizer Agent 実装・監督台帳

[仕様 v1](design_agent.md) と [期待値](agent_cases.json) が正本。完了欄は監督の PASS 後に更新する。実行したコマンドと検証結果は末尾の実績を参照。

## 監督モデルと effort

監督の第一候補は Codex の `gpt-6.2-sol` / medium、Claude Code なら `claude --model sonnet --effort medium`。実装担当の Sol とは独立したセッションを使う。同じモデルを使ってよい。以下はこの案件の推奨初期値で、性能比較の実測値ではない。

|役割・票|Codex|Claude Code|effort|
|---|---|---|---|
|監督の通常運用、証跡確認、担当割当|gpt-6.2-sol|sonnet|medium|
|監督の M1/M2 統合判定、B01〜B03 と D01〜D04 のレビュー|gpt-6.2-sol|sonnet|high|
|Sol 担当の通常実装|gpt-6.2-sol|sonnet|medium|
|A03、B01〜B03、D01〜D03 の実装|gpt-6.2-sol|sonnet|high|
|Luna 担当のテスト、定型実装、計測|gpt-6-luna|sonnet|medium|

票別の指定を担当名より優先する。B02 は B01 と独立した実装セッションで進められる。8GB 機では重いビルドと計測を直列実行。同一原因で2回差し戻した場合は最小再現を添えて独立した high レビューを行う。それでも未解決なら Astra / Opus 等への相談を検討する。権限や仕様の判断は末尾の利用者確認ルールに従う。

開始時に実際に選べるモデルと effort を確認し、票ごとに使用モデル、effort、担当セッションを記録。利用不能なら同等の設定に差し替え、その理由も残す。Claude の別名と対応値は [Claude Code のモデル設定](https://code.claude.com/docs/en/model-config) を参照。Codex の ID はこの作業環境での候補。

## 着手時の指示

**Sol に渡す文面**

> docs/design_agent.md と docs/agent_tasks.md を読み、まず A01 だけを担当してください。基準コミットからの差分を確認し、A01 の契約を固定してビルド結果と変更ファイルを監督へ返してください。承認後は依存順に自分の作業票を1件ずつ進め、各票で証跡を残してください。期待値を実装に合わせて変更しないでください。

**Luna に渡す文面**

> docs/design_agent.md と docs/agent_tasks.md を読み、まず A02 の独立テストを docs/agent_cases.json から作ってください。A01 承認後は A04 に進めます。実装前の失敗と実装後の成功を区別して報告してください。Sol の担当ファイルに変更が必要なら、監督に契約変更を提案してください。

**監督に渡す文面**

> docs/agent_tasks.md の状態を管理し、まず A01 と A02 を開始可能にしてください。依存票が PASS の作業だけ割り当て、変更を統合した同一コミットでゲートを再実行してください。実行不能は BLOCKED とし、未計測の速度を報告しないでください。判断の範囲と差し戻し条件は本書に従ってください。

## 分担と依存関係

各チェック欄は監督の PASS 時のみ更新。並行作業は別ブランチか別作業コピーで行う。同じ作業コピーなら順番に進める。A01 後は Agent 配下のサブディレクトリ単位で担当を固定。Program.cs、csproj、sln、共通契約は Sol のみ編集。台帳と仕様の更新は監督が担当。

|完了|票|担当|先行 PASS|変更範囲と完了条件|
|---|---|---|---|---|
|[x]|A01|Sol|なし|プロジェクト、Contracts/、Cli/、Program.cs、Fs.Core の friend 指定。下記の型を固定。help、引数検証、JSON 往復、異常入力の self-test。未実装機能は明示的に失敗させる|
|[x]|A02|Luna|なし|scripts/Test-Agent.ps1 とテスト用 fixture 作成関数。期待値の自己検査を単独実行。exe 指定時に不正なダミー出力を与えて不合格になることを示す|
|[x]|A03|Sol|A01|Scan/ に実走査と root 検証。偽列挙器で除外枝の Read 呼出0、空ファイル、アクセス拒否、深さ257、ルート失敗を検証|
|[x]|A04|Luna|A01|Query/ に find、map、応答上限処理。配列入力で期待値6件、兄弟順を反転した同一結果、200件制限、長い日本語パスで256 KiB制限を検証|
|[x]|A05|Sol|A02,A03,A04|単発 CLI を結線。A03/A04 のテストを --self-test に登録。M1 を通す。ここで常駐不要の利用者に渡せる|
|[x]|B01|Sol|A05|Cache/ に予算付き Entry ブロック、worker 内の構築・再生・破棄。偽予算で境界ちょうどと1 B不足、partial の非保持、別条件への再生を検証|
|[x]|B02|Sol|A05|Session/ に親の状態機械と子起動、通信、終了処理。偽時計・偽メモリ・偽子で下記遷移テスト。実子との接続は B03|
|[x]|B03|Sol|B01,B02|Program.cs で serve と内部 worker を接続。単発実行と AOT 発行物で self-test。標準出力にログを混ぜない。子異常後の復帰を確認|
|[x]|B04|Luna|B03|Test-Agent.ps1 に Session モードとプロセス終了検査を追加。scripts/Measure-Agent.ps1 を作り、M2 と計測表を提出|
|[x]|B05|Sol|B04|README.md / README-jp.md に実動例、古い結果の扱い、解放方法、実測条件を記載。配布スクリプト変更は別承認。監督が最終回帰を確認|

### A01 で合意する最小の内部契約

型は DirSizer.Agent 名前空間。既存のグローバル名前空間の型を再定義しない。以下は C# 宣言の要点。Request/Response は仕様のフィールドを PascalCase で持ち、外部名は JSON 契約に固定する。

```csharp
readonly record struct Entry(string RelativePath, bool IsDirectory, long Bytes);
readonly record struct ScanReport(int Skipped, string? Error);
interface IEntrySource {
    ScanReport Visit(Action<Entry> accept, CancellationToken stop);
}
interface IQuery {
    void Accept(Entry entry);
    Response Finish(ScanReport scan);
}
interface IWorker : IDisposable {
    int Pid { get; }
    WorkerReply Execute(Request request, bool retain, long budgetBytes);
}
readonly record struct WorkerReply(Response Result, long IndexBytes, bool Retained);
```

- A03 提供 DiskSource(string root)、A04 提供 QueryFactory.Create(Request)。Visit は親ディレクトリを子より先に通知。ファイルでは Bytes が論理長、ディレクトリでは0。Error は致命的な場合のみ。A05 は Visit(query.Accept, stop) の戻り値を Finish に渡す。初版は任意のフィルター枝刈りを省略してよい。
- B01 は構築時に query.Accept と索引追加を同じコールバックで実行。再生は同じ Visit 契約。B02 は TimeProvider、Func<long?>（空きバイト）、Func<IWorker> を注入可能にする。親が source 以外の世代・経過時間を埋め、worker は scan/build/hit と予算超過を返す。内部通信は root を起動引数、要求を Request/Retain/BudgetBytes の JSON、応答を WorkerReply の JSON とする。外部の行上限は内部応答に適用しない。起動は発行 exe または apphost、shell 無効、ArgumentList 使用。
- テストは各担当配下に置き、無依存の静的 Run() から失敗時に例外。A05/B03 で集約し、失敗時は非0。A01 の仮実装が残っていないことを統合時に確認。

## 再現手順と判定

リポジトリ直下の PowerShell 7 から実行。以下の Agent 関連コマンドは実装後のもの。既存の dotnet SDK、Native AOT 用の C++ ツールチェーンが前提。実機のドライブ全体や管理者権限は不要。

```powershell
git rev-parse HEAD
dotnet --version
dotnet build DirSizer.sln -c Release
dotnet run --project src/DirSizer -c Release --no-build -- --self-test
dotnet run --project src/DirSizer.Fs -c Release --no-build -- --self-test
dotnet publish src/DirSizer.Agent -c Release -r win-x64 --self-contained true -o artifacts/agent-review
$exe = (Resolve-Path ./artifacts/agent-review/dirsizer-agent.exe).Path
& $exe --self-test
./scripts/Test-Agent.ps1 -Mode Fixture
./scripts/Test-Agent.ps1 -Mode Cli -Exe $exe
# M2 以降
./scripts/Test-Agent.ps1 -Mode Session -Exe $exe
./scripts/Measure-Agent.ps1 -Exe $exe -Files 10000 -Runs 30
./scripts/Measure-Agent.ps1 -Exe $exe -Files 100000 -Runs 30
git diff --check
```

各コマンドの終了値を直後に確認し、失敗したらその行を記録する。scripts は失敗時に throw または非0終了。計測ログは artifacts/agent-review-results/ に置き、引き継ぎ時に要約を台帳へ残す。

### M1 単発

1. A02 は artifacts 下の固有一時フォルダに JSON の files を指定バイト数の ASCII で作成し、emptyDirs も作る。Fixture モードは存在、長さ、件数、期待値の matched と truncated の整合を確認。テスト成果物は固有フォルダ内だけで扱う。
2. Cli モードは request を引数配列に変換し、全6件で expected の各キーを比較。順序、大小文字、数値型も照合。全件 v=1、scan、世代と ageMs が0、reason=null。各終了値と code が一致し、stdout が正確に1行。未知引数、重複、root 不在、under の逸脱も検査。invalid の root 上書きだけは serve で検査。
3. 実際の除外フォルダが結果に出ないことに加え、偽列挙器で未走査を証明。reparse 属性はファイルとディレクトリ双方で試す。子の拒否で code=3 / skipped=1、ルート拒否で1。既存2ツールの self-test と AOT 発行が成功。単発の終了後に子がいない。

### M2 セッション

|操作|合格条件|
|---|---|
|off で6件実行、各回 status|M1 と同じ結果、PID null、indexBytes=0|
|keep で最初に狭い find、次に map と全域 find|build → hit、同一世代。単発と全行一致|
|保持中に new.cs を追加して再検索、続いて fresh|hit では旧結果、fresh で1件増、世代増加。削除と改名でも確認|
|idle-sec 5 で応答後 status を毎秒実行|8秒以内に元の子が終了、PID null、次回 build。偽時計で検索中は解放されない|
|keep で release を2回、続いて EOF|両方成功、元の子が消失。別試行で保持中 EOF と親異常終了も検証|
|予算超過、次回、release 後再試行|scan/budget、再構築抑止、再試行。結果欠落なし。偽値で空き511/512 MiB、取得失敗、回復も検証|
|不正5件、壊れた JSON、64 KiB超、正常行|各2、次の正常行が成功。子の異常終了を模擬して1、次回成功|

実子の終了は起動時に取得した Process ハンドルで確認する。テストが起動した対象だけを扱う。OS 全体をメモリ不足にする試験は行わない。

### 計測と採否

100ファイルごとに1フォルダ、10件に1件 .cs、残り .txt、各1 B。除外なしで find "*.cs" limit 30 を比較。単発、serve off、idle 初回、hit、release 後の再構築を別々に測る。初回は別記して反復30回の中央値と p95（昇順29番目）を記録。親から要求送信〜応答読取、単発は起動〜終了。OS キャッシュは消さず、実行順、CPU、RAM、OS、ビルド、件数、出力バイト、親子別のピーク working set、private bytes の標本最大、解放後の親の使用量を記録。短命プロセスで採れない値は欠測扱い。

比較用に Get-ChildItem -Recurse -File -Filter *.cs と、利用可能なら rg --files --hidden --no-ignore -g "*.cs" も同じ木で測る。全件列挙と上位30件応答は出力量が異なるので別表。常駐推奨の暫定条件は10万件で hit の中央値が serve off の半分以下、かつ p95 が悪化せず、解放後に子が残らないこと。未達なら off を推奨したまま原因を記録。損益分岐は build + (n−1)×hit が n×off を下回る最小回数。機能合格と推奨判断を分ける。

## 監督の権限と記録

担当本人の申告だけで完了にしない。先行票、差分範囲、再現結果を確認し、票単位で下記1行を追記。M1/M2 は統合コミットで再検証。失敗時は最小再現と期待値を添えて担当に戻す。環境不足は BLOCKED、再現する不具合は FAIL。仕様内の修正・担当交代・再試験は監督が決められる。

```text
日付 | 票 | 担当・監督の各セッション/モデル/effort | commit | PASS/FAIL/BLOCKED | 実行コマンドと終了値 | 実測・差分・残課題 | 次の担当
```

外部 JSON の破壊的変更、既定の常駐化、予算引上げ、探索範囲拡大、管理者権限、永続保存、ファイル内容の公開、配布は利用者の判断に戻す。Astra の指名は不要。仕様と期待値が衝突した場合は当該票だけ停止し、監督が両者を突き合わせて変更理由を記録する。

## 容量調査の追加票（M1 後、M2 と独立）

[usage 仕様と合格例](design_usage.md) を正本とする。B 系と共通ファイルを同時編集しない。D03 の統合時点で B 系の変更があれば取り込んでから再試験する。

|完了|票|担当|先行 PASS|変更範囲と完了条件|
|---|---|---|---|---|
|[x]|D01|Sol|A05|Usage/Probe.cs にハンドル単位の情報取得と差替可能な IUsageProbe を作る。通常、圧縮、スパース、ID 不明、共有違反、4 GiB 超を偽値で確認。実 NTFS の通常ファイルでも照合|
|[x]|D02|Sol|D01|Usage/Aggregate.cs に走査と集計を実装。除外方針を呼出単位で切り替え、既存 find/map の既定を維持。仕様の数値例、順序反転、予算超過、リンク先が範囲外の例を自動化|
|[x]|D03|Sol|D02|Cli/ と Program.cs に単発 usage と専用 JSON 型を追加。AOT で発行し --self-test、M1 を再実行。serve では拒否。README 日英に解放量の注意と使用例を追記|
|[x]|D04|Luna|D03|scripts/Test-AgentUsage.ps1 -Exe $exe を新設。仕様の実機試験を実行し、API 値、期待値、実測時間、未試験項目を報告。監督が high で再判定|

## M2 後の別チケット（今回の完了条件外）

- C01 Luna — MCP stdio アダプター。対応クライアントと SDK の AOT 適合を検証してから4ツールを登録。ツール一覧・6件の一致・release・切断を実クライアントで試す。MCP の起動設定は利用者の承認後に変更。
  - 実装・確認済み（2026-12-24）。公式 SDK は使わず System.Text.Json で実装。`Test-Agent.ps1 -Mode Mcp` は 2026-07-28 と 2025-06-18 の両方で fixture 8件、更新、release、EOF に合格。Claude Code 2.1.356 から一時設定で接続し、ツール4個の一覧、Session の *.cs 8件の一致、引数誤りの通知、終了後の残存プロセス0を確認。release は実クライアントではなく同スクリプトで確認。利用者の設定への登録は未実施。
- C02 Sol — 再構築コストとメモリ計測を基に、ディスク索引試作の採否を提案。起動時間、更新検出漏れ、破損復旧、削除方法、保存量を比較し、承認前は保存機能を導入しない。
- C03 監督 — recent / changed_since / search_content / read_batch は各々の権限と出力制約を先に設計し、独立票に分ける。v1 の試験に混ぜない。

## 実績

2026-12-23 に `93da42592fbcd2f987247426fe853e7ebd6f9e57` から開始。基準 `3cdcb2f` からの差分は設計・台帳・期待値・ロードマップ。選択可能な `gpt-6.2-sol`（medium / high）と `gpt-6-luna`（medium）を確認済み。監督は起動済みの `/root` セッションを使用。SDK は .NET 8.0.425、Windows は 10.0.19045 x64、試験木を置く C: は NTFS。全ビルド・計測を直列に実行する。

|日付|票|担当セッション / モデル / effort|対象|判定|監督が確認したコマンドと結果|次工程|
|---|---|---|---|---|---|---|
|2026-12-23|基線|監督 `/root`|`93da425`|PASS|`dotnet build DirSizer.sln -c Release -m:1 -p:NuGetAudit=false` → 0、警告 0。`dotnet <Release DLL> --self-test` は DirSizer 8 件、DirSizer.Fs 39 件、各 0。`dotnet run --no-build` の apphost はこの作業コピーにあるランタイムファイルで起動に失敗したため、DLL を .NET ホストから直接実行した。|A01/A02|
|2026-12-23|A02|実装 `/root/luna` / `gpt-6-luna` / medium、監督 `/root`|初回提出|FAIL|レビューで試験木が `artifacts/` の範囲外と判明。空行を許容し、CLI の異常入力・厳密な型比較・実行時間上限を欠いた。試験木の配置と後片付け、1 行の生バイト検査、数値型と異常入力の確認を差し戻した。|Luna 修正|
|2026-12-23|A01|実装 `/root/sol_a01` / `gpt-6.2-sol` / medium、監督 `/root`|`95a68ad`|PASS|隔離した `ArtifactsPath` で Release ソリューションビルド 0、警告 0。Agent の `--self-test` と `--help` 各 0。独立 CLI 6 例でコードと JSON を照合（不正値 2、未結線機能 1）。JSON の往復、重複キー、壊れた UTF-16 エスケープも確認。`git archive` から同コミットを Native AOT 発行し、発行 exe の `--self-test` も 0。|A03/A04|
|2026-12-23|A02|実装 `/root/luna` / `gpt-6-luna` / medium、監督 `/root`|`95a68ad`|PASS|`pwsh -NoProfile -File scripts/Test-Agent.ps1 -Mode Fixture` → 0（12 ファイル、11 ディレクトリ、6 ケース）。`-Mode Cli -Exe <ダミー>` は LF 終端の `{}` に対し、必須フィールド欠落で 1。不存在の root に対する試験は実在しない試験木の子を指定するよう修正。実 Agent の CLI 照合は M1。|A05（A03/A04 待ち）|
|2026-12-23|A04|実装 `/root/luna` / `gpt-6-luna` / medium、監督 `/root`|初回提出|FAIL|ケース1の `truncated: true` と、配列テストの全件 `false` が不一致。期待値を正本に合わせ、降順投入のヒープ置換、大小文字の同順位、`under` の境界を追加。選抜後の線形検索とフィルターなしの祖先分割も差し戻した。|Luna 修正|
|2026-12-23|A03|実装 `/root/sol_core` / `gpt-6.2-sol` / high、監督 `/root`|`95a68ad` + `Scan/`|PASS|`dotnet build src/DirSizer.Agent -c Release` → 0、警告 0。Release DLL を読み込んで `ScanSelfTests.Run()` を個別実行 → 0。6 除外名の Read 呼出 0、ファイル・ディレクトリの reparse 除外、子拒否で skipped 1、深さ 256 の処理と 257 の除外、ルート拒否を照合した。|A05（A04 待ち）|
|2026-12-23|A04|実装 `/root/luna` / `gpt-6-luna` / medium、監督 `/root`|`95a68ad` + `Query/`|PASS|`dotnet build src/DirSizer.Agent -c Release` → 0、警告 0、Release DLL の `QuerySelfTests.Run()` → 0。配列6件、兄弟順反転、降順投入から上位200件、同順位、long 上限、256 KiB 内の最長行列を照合。`ResponseLimit.Apply` は出力境界で適用する。|A05|
|2026-12-23|A05 / M1|実装 `/root/sol_a01` / `gpt-6.2-sol` / medium、監督 `/root`|`3554c9d36a21819932867ce7b84a3a0cb978cdbb`|PASS|`dotnet build DirSizer.sln -c Release -m:1` → 0、警告 0。既存 Release apphost のセルフテスト 8 件と 39 件、Agent managed/AOT `--self-test`、fixture、managed/AOT CLI（正常6件、拒否7件）、win-x64 Native AOT 発行、CRLF を許容した `git diff --check` は各 0。実 NTFS の junction を除外し、junction 自体と junction 配下の root を拒否。単発は `DiskSource.Visit` を同一プロセスで実行することを差分で確認。`artifacts/agent-review-results/m1.log` / `m1-ntfs.log`。|B01/B02/D01|
|2026-12-23|B01|実装 `/root/sol_core` / `gpt-6.2-sol` / high、監督 `/root`|`3554c9d` + `Cache/`|PASS|Release ビルドと `CacheSelfTests.Run()` → 0。ブロック確保と UTF-16 分の課金が予算ちょうどの場合と 1 B 不足の場合、部分走査の非保持、別条件の再生、キャンセル、再生中エラー、内部応答に外部上限を適用しないことを照合。再生失敗時は索引を解放し、失敗用の外枠を返すようレビューで確認した。|B03（B02 待ち）|
|2026-12-23|D01|実装 `/root/sol_usage` / `gpt-6.2-sol` / high、監督 `/root`|`3554c9d` + `Usage/Probe.cs` とテスト|PASS|Release ビルドと `UsageProbeSelfTests.Run()` → 0。偽値で通常、圧縮、スパース、ID 不明、共有違反、4 GiB 超を検証。`RunRealNtfs(artifacts)` → 0。通常ファイルは論理 131073 B、割り当て 135168 B、リンク 1 で独立した `NtQueryInformationFile` と一致。ディレクトリへの型変化も検出。|D02|
|2026-12-23|B02|実装 `/root/sol_session` / `gpt-6.2-sol` / high、監督 `/root`|`6f15f4d` + `Session/`|PASS|Release ビルドと `SessionSelfTests.Run()` → 0。偽時計・偽メモリ・偽子で保持、世代、fresh、idle、511/512 MiB、取得失敗と回復、予算抑止、子異常後の復帰を照合。64 KiB 境界と以降の復帰、内部応答の無削減、パイプ切断中の走査キャンセルも確認。|B03|
|2026-12-23|D02|実装 `/root/sol_usage` / `gpt-6.2-sol` / high、監督 `/root`|`6f15f4d` + `Usage/Aggregate.cs` とテスト|PASS|Release ビルドと `UsageAggregateSelfTests.Run()` → 0。仕様例の各行・全体値、順序反転、上位制限、両 sort、リンク辞書の上限、範囲外リンク、観測値の矛盾、型変化・拒否、加算オーバーフロー、除外方針を照合。|D03（B03 の共通ファイル確定待ち）|
|2026-12-23|B03|実装 `/root/sol_core` / `gpt-6.2-sol` / high、監督 `/root`|`22273ee556463a58d3244d66438c6b31e4899bbc`|PASS|分離した出力先で Release ビルド・win-x64 Native AOT 発行・両 `--self-test` は各 0。通常 apphost と発行 exe に対し、監督がオフ走査、build→hit、子の強制終了→worker_error→次の build、保持中の EOF、親の強制終了後に、確保済み子プロセスハンドルが終了シグナルを返すことを独立に照合。先行出力先では AOT 発行後の apphost にランタイムファイルが残るため、以降は通常と AOT の中間出力を分離。|B04/D03|
|2026-12-23|B04 計測|実装 `/root/luna_measure` / `gpt-6-luna` / medium、監督 `/root`|初回提出|FAIL|計測用 serve の stdin が未リダイレクト、keep に idle 専用引数、拒否される WMI の呼び出しが残存。応答本体から PID を読む点、送信前の計時開始、実出力バイト、圧力の識別、解放後の標本を修正依頼。100ファイルで全経路を実行してから再提出。|Luna 修正|
|2026-12-23|D03|実装 `/root/sol_usage` / `gpt-6.2-sol` / high、監督 `/root`|`d88ef519fb1c9ac4cd34e120701d6bf2505175f7`|PASS|Release ソリューションビルド、既存2ツールの self-test（8件と39件）、Agent managed/AOT `--self-test`、win-x64 AOT 発行、M1 fixture と CLI 13件、差分チェックは各 0。別試験で `obj` の集計、limit 後の全体値、root 不在、serve の usage 拒否後の復帰を確認。find/map の単発と worker は `DiskSource` だけに依存し、`IUsageProbe` 呼び出しは usage に限定。`artifacts/agent-review-results/d03.log` / `d03-usage.log`。|D04|
|2026-12-23|B04 セッション|実装 `/root/luna_session` / `gpt-6-luna` / medium、監督 `/root`|初回提出|FAIL|idle の子を期限後に PID で開き直す点と、release 前に元の子のハンドルを取得しない点を差し戻し。予算抑止を実証するため、超過後に木を縮小し、release まで scan が続き、解放後に build に戻る試験を要求。|Luna 修正|
|2026-12-23|B04 計測|実装 `/root/luna_measure` / `gpt-6-luna` / medium、独立レビュー `/root/sol_core` / `gpt-6.2-sol` / high、監督 `/root`|2回目提出|FAIL|`off` への予算引数、PowerShell の予約変数 `$PID`、初回標本の重複、子の未採取が残存。独立レビューで圧力時にログが残らないこと、経過時間に応答後処理が入ること、解放前後のプロセス標本の混用も指摘し、判定と採取の修正を依頼。|Luna 修正|
|2026-12-23|B04 セッション|実装 `/root/luna_session` / `gpt-6-luna` / medium、監督 `/root`|`d88ef51` + 試験スクリプト修正|BLOCKED|実行で off の6件照合と不正・過大入力からの復帰は PASS。keep、異常終了、idle、予算の各実機試験で `pressure` を観測。保持が解除される `build/pressure` も環境待ちとして扱う。release 応答の世代は終了後の 0 に照合し、次の build で世代が進むことを確認する。`artifacts/agent-review-results/b04-session-phases.log`。|本計測と統合再試験|
|2026-12-23|B04 計測 / D04|再割当 `/root/sol_measure_finish` と `/root/sol_usage_finish` / `gpt-6.2-sol` / high、監督 `/root`|修正作業|着手|Luna の利用枠に達したため、残っている差し戻しの修正を Sol high に再割当。D04 の初回では圧縮・スパースの API 値が一致したが、`map` が `obj` を返すという試験側の誤った期待で FAIL。|監督が両スクリプトを再実行|
|2026-12-23|D04|実装 `/root/luna_usage` / `gpt-6-luna` / medium、修正 `/root/sol_usage_finish` / `gpt-6.2-sol` / high、監督 `/root`|`d88ef51` の AOT 発行物|PASS|`scripts/Test-AgentUsage.ps1 -Exe <AOT exe>` → 0、7項目、BLOCKED なし。通常ファイルを別ハンドルで、圧縮・スパースを `GetCompressedFileSizeW` で照合。3→2→1名のハードリンク、空ディレクトリ、obj、junction、find/map の従来動作も実機で一致。API 値、期待値、各 CLI の所要時間は `artifacts/agent-review-results/d04-ec610ceb690749c08d5e4b8978584e42.json`。|D系完了|
|2026-12-23|B04 / M2|実装 `/root/luna_session` と `/root/luna_measure` / `gpt-6-luna` / medium、修正 `/root/sol_measure_finish` / `gpt-6.2-sol` / high、監督 `/root`|`076347fe154eab7767148f9a15d64baab2b0aa93` の AOT 発行物と統合試験スクリプト|PASS|Native AOT、`--self-test`、M1 CLI 13件 → 0。`Test-Agent.ps1 -Mode Session` → 0。off、不正入力、鮮度、release、EOF・親と子の異常、idle、実予算超過→保持抑止→解放後の再構築を照合。計測 `-Files 10000/100000 -Runs 30` は全7経路で各30標本の成功ログを取得。10万件の初回と1万件の再試行は保持経路で `pressure` により 2、記録を保持。試験木の作成を軽量化し、計時外で計測ホストの割り当てを回収して再試行した。|B05|
|2026-12-23|B05 / 最終回帰|実装 `/root/sol_readme` / `gpt-6.2-sol` / medium、監督 `/root`|`076347f` の AOT 発行物と最終試験スクリプト|PASS|日英 README の単発 find/map と NDJSON 例を実行 → 0、build→hit→build→release を照合。計測表の hit を実際の `keep` に修正。Git の差分チェック、Agent self-test、fixture、CLI 13件、Session 全経路、D04 実機7項目を再確認。計測の7経路×30標本と各初回を数え直し、中央値、p95、採否、損益分岐を再計算。`artifacts/agent-review-results/final-regression.log`。|対象工程完了|

### M2 計測結果

成功ログは `artifacts/agent-review-results/measure-10000.json` と `measure-100000-retry.json`。1ファイル 1 B、100ファイルごとに1ディレクトリ、10% が `.cs`、`find *.cs --limit 30`、初回は別記し、反復30回から中央値と95パーセンタイル（p95）を算出。Intel Core i5-7300U、物理メモリ 8082 MiB、Windows 10.0.19045 x64、Release Native AOT 0.7.1。OS キャッシュは消去せず、各データセットの実行順、初回、出力バイト、標本値、親子別メモリと解放後の親を JSON に記録。短命で未採取の値は null。

|ファイル数|単発|serve off|idle 初回|hit|release 後の再構築|
|---:|---:|---:|---:|---:|---:|
|10,000|49.973 / 70.467|91.110 / 117.828|132.330 / 152.310|1.247 / 1.923|84.758 / 87.376|
|100,000|246.670 / 328.940|264.687 / 344.224|295.954 / 357.374|9.658 / 14.089|244.127 / 346.806|

上は中央値 / p95（ms）。参考の全件列挙は出力件数が異なるため別表。

|ファイル数|Get-ChildItem|rg|
|---:|---:|---:|
|10,000|59.492 / 77.743|66.235 / 92.392|
|100,000|497.909 / 630.988|334.235 / 438.152|

10万件では hit の中央値は off の約 3.65% で、p95 も短縮。解放後に子が終了することをプロセスハンドルで確認。idle の初回と off・hit の中央値から求めた損益分岐は2回。同一ルートで繰り返す場合に idle を選ぶための暫定条件を満たした。既定は off。圧力で保持を止めた試行は hit 標本に含めず、`measure-100000.json` と `measure-10000-retry.json` に保存した。
