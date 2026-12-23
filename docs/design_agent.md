# DirSizer Agent 設計 v1

設計の基準コミットは `3cdcb2f`。以下は v1 の契約と検証条件。実装状況と実測結果は [作業票・監督台帳](agent_tasks.md) を参照。[共通テストデータ](agent_cases.json)

## 利用者が選ぶメモリの使い方

|用途|起動例|終了・解放|
|---|---|---|
|8GB PC の通常作業、単発 CLI| `dirsizer-agent find "*.cs" --root .` |毎回走査して終了。索引ファイルも常駐プロセスも残さない|
|AI クライアントから省メモリで連続利用| `dirsizer-agent serve --root . --cache off` |窓口だけ待機。問い合わせごとに走査用子プロセスを終了|
|短時間に繰り返し探索| `dirsizer-agent serve --root . --cache idle --idle-sec 60 --budget-mib 64` |初回に索引を作り、最後の応答から60秒後に子を終了|
|大きなリポジトリで長時間探索| `dirsizer-agent serve --root . --cache keep --budget-mib 128` |明示解放、メモリ不足、セッション終了のいずれかまで保持|

既定は off。一般の単発 CLI は serve を探さない。常駐モードを選んだクライアントが同じ標準入出力接続を使い続ける。Windows サービス、自動起動、ネットワーク待受、管理者への昇格は行わない。1接続1ルートで、別接続は予算を共有しない。8GB 機ではまず単発、繰り返し検索が遅い場合だけ idle を試す。窓口のメモリも不要なら接続を閉じる。

OS のページファイル設定には触れない。ページアウトの時期や再読込の遅延を制御できないので、解放条件は子プロセス終了で検証する。64 MiB は索引用データの予算。親子のランタイム、走査スタック、応答、OS キャッシュを含む物理メモリ上限ではない。ディスク索引は後述の計測後に判断する。

## 実装境界

- 新設する `src/DirSizer.Agent` は net8.0-windows / win-x64、AssemblyName は dirsizer-agent。既存 DirSizer.csproj の AOT 設定、asInvoker manifest、標準の workstation GC を使う。Core と Fs.Core のみ参照。LINQ 禁止、JSON は System.Text.Json のソース生成。既存 exe の引数、集計、配布は変更しない。
- `CLI → Request → QueryEngine ← IEntrySource`。単発はプロセス内で実行。serve は軽量の親が同じ exe の内部 worker を起動し、リダイレクトした標準入出力で同じ DTO を渡す。MCP は同じ親に接続する別の入口（mcp）で、serve は独自 NDJSON。
- Fs.Core に InternalsVisibleTo("dirsizer-agent") を追加。RootPath.Normalize、FindFirst の factory、IDirectoryEnumerator.Read、IEntrySink を利用。既存 Walker は容量上位用で、0バイトが落ち、除外前に子が登録されるため変更せず別の sink を作る。列挙時の span はコールバック中だけ有効。単一スレッドの反復 DFS、深さ上限256、超過は partial。ファイル全件のリストを作らず、未訪問ディレクトリと選抜結果のみ保持する。幅の広い木のピークも測る。
- `Entry(relativePath, isDirectory, long bytes)` を同期的に消費。ルート自身は流さない。空ディレクトリ、0バイト、同一実体の別名も各パス1件。通常走査と索引再生で同一の選別器を通す。索引は走査順の Entry 配列で十分。照合は線形、上位 K は最大ヒープ、最後に整列。速度目標を満たせない場合のみ追加索引を検討。
- 既存 DirSizer.Index は全ボリュームの MFT、USN、容量差分用。ファイル単位の変更履歴や一般ユーザー向けキャッシュと混用しない。現行 IEntrySink に更新時刻はない。recent のために全ファイルを追加 stat しない。

## CLI と問い合わせ契約

```text
dirsizer-agent find <name-glob> [--path-filter <glob>] [--under <dir>] [--limit N] [--root <dir>] [--gitignore on|off]
dirsizer-agent map [--depth N] [--under <dir>] [--limit N] [--root <dir>] [--gitignore on|off]
dirsizer-agent serve --root <dir> [--cache off|idle|keep] [--budget-mib N] [--idle-sec N] [--gitignore on|off]
dirsizer-agent --help | --self-test
```

単発の root 省略は現在地。値は空白区切りのみ。未知、重複、対象外引数は拒否。stdout は UTF-8 BOM なし、1行1 JSON、診断は stderr。help と self-test のみ人向け。serve は1行最大64 KiB、順次応答、改行で flush。超過時は改行まで読み捨て、エラー1件で復帰。EOF で終了。例は同じセッションの別々の要求。

```jsonl
{"op":"find","name":"*Service*.cs","under":"src","pathFilter":"**/*.cs","limit":20}
{"op":"map","depth":2,"fresh":true}
{"op":"status"}
{"op":"release"}
```

- CLI の path-filter は JSON の pathFilter。他は同名。root とキャッシュ設定は起動時に固定。fresh は serve の find/map 限定で既定 false。status/release は引数なし。JSON の型、大小文字、未知フィールド、重複キーを厳密検証。単発と off は常に実走査。
- root は既存のローカルドライブ配下のディレクトリ。ドライブ直下、UNC、デバイスパスは対象外。正規化後の祖先を含め reparse point を拒否。under は既定 "."、ルート相対。絶対、ドライブ指定、空要素、単独の "." 以外のドット要素、".."、コロン、末尾空白や末尾ドットを拒否。パスは要素境界で比較。under は結果フィルターで、存在しなければ成功0件と notice=under_not_found。索引を作らない走査では、under の祖先・自身・子孫だけを開く。列挙中はファイルを含む全 reparse point と、名前が .git / bin / obj / node_modules / artifacts / dist のディレクトリをキュー投入前に除外。明示した root 自体には除外名を適用しない。隠し属性だけでは除外しない。v1 は信頼するローカル作業木のメタデータのみ扱う。並行したリンク差し替えに対する隔離機能は提供しない。
- gitignore は既定 on。Git リポジトリの中だけで .gitignore を適用し、無視されたディレクトリは開かない。root が途中のディレクトリなら、リポジトリの先頭から root までの .gitignore も読む。入れ子のリポジトリは外側の規則を継承しない。深いファイルを優先し、同じファイル内では後の行を優先、! で取り消す。Windows の Git に合わせて大小文字を区別しない。追跡済みでも規則に一致すれば除外する（rg と同じ）。.git/info/exclude、全体設定の excludesFile、.ignore、POSIX 文字クラスは対象外。読めない、リンク、1 MiB 超の .gitignore は無視する。いずれも結果が多くなる側に倒す。root 自体は判定しない。serve では起動時に固定する（索引と問い合わせの条件を一致させるため）。適用時は1ディレクトリ分の項目を一時保持する。usage は常に全件。
- find はファイルのみ。name は必須のファイル名 glob、部分一致は両端に * を付ける。pathFilter は root 相対で under と AND。Core の FileFilter の構文と一致判定をそのまま利用。再生時も親要素ごとに Enter して Matches を呼ぶ。索引を作らない走査は under と交差しない枝を開かない。Enter が空配列の枝も省略可能（未実装）。索引構築時は問い合わせによる枝刈り禁止。
- map は under 自身を深さ0とし、その下の深さ1〜depth（既定2、1〜8）のディレクトリを返す。各行は直下のファイル件数と論理バイト合計。under 直下のファイルとさらに深い子孫は加算しない。上限深さのディレクトリ内も直下ファイルまで読む。親が先に流れるので、上位 K に残るディレクトリのみ辞書で加算し、追い出した行は破棄する。
- 共通 limit は既定30、1〜200。出力は root 相対、区切り /、元の大小文字を保持。比較は OrdinalIgnoreCase、同順位は Ordinal。集計キーは Ordinal。matched は制限前の行数。整列後の先頭から limit と応答全体256 KiB（LF 込み）の両方に収まる最長の列を返す。省略は truncated、走査失敗は partial と区別する。

### 応答

```json
{"v":1,"code":0,"items":[{"path":"src/A.cs","bytes":0}],"matched":1,"truncated":false,"skipped":0,"source":"scan","generation":0,"ageMs":0,"reason":null,"excluded":0,"notice":null,"upToDate":true}
```

excluded は under の下で、名前により除外したディレクトリと .gitignore により除外したファイル・ディレクトリの数（除外した中は数えない）。0 でなければ、一致0件でも除外した中に存在し得る。notice は通常 null。under が除外ディレクトリ自身かその中なら under_excluded、見つからなければ under_not_found（リンク経由は辿らないため、これに含む）。いずれも code=0 で、中を調べるにはその場所を root に指定し、中のファイルも規則に一致する場合は gitignore を off にする。partial で存在を判定できないときは null。reason とは独立で、単発・構築・再生で同じ値になる。失敗と status / release では excluded=0、notice=null。usage には付けない。

map 行は path, files, bytes。全フィールド必須。skipped は読めなかった子ディレクトリ数（規定除外を含まない）。code は 0 成功、1 ルート読取不能・内部エラー、2 入力不正、3 部分走査。単発の終了値も同じ。1/2 は items 空、他の数値0（v/code 除く）、truncated=false、source=none、reason=root_unreadable / worker_error / invalid_request。3 は取得済みの行を返し reason=partial。serve は要求失敗でも継続し、正常 EOF は終了値0。

source は scan / build / hit / update / none。update は変更のあったディレクトリだけを読み直した結果。upToDate は、走査するか変更ジャーナルを確認して要求時点の状態を反映したとき true、確認できない hit と失敗、status / release では false。generation は親が成功した構築・更新ごとに1から増やす。非保持時0、ageMs は構築・更新の完了からの単調時計での経過時間。status と release は source=none、items 空、matched/skipped=0、truncated=false、現在の generation/ageMs を返し、さらに cache, workerPid（未起動なら null）, indexBytes を付ける。release は終了確認後の値。reason は通常 null、退避時は下記の理由。失敗・partial が優先。

## 保持と鮮度

1. 親は初期状態 Empty。最初の問い合わせで子を1個だけ起動。off は走査結果を受け取って子の終了確認後に応答。idle/keep は走査と選抜を同時に行い全域の索引を構築。完全成功時のみ Ready とし source=build。partial は保持せず scan。
2. Ready は要求ごとに下記の変更ジャーナルを確認し、変更がなければ同じ世代を再生して hit、あれば差分だけ読み直して update。確認できないボリュームでは hit / upToDate=false で、編集後や存在確認には fresh=true を指定する。fresh は旧子を終了してから再構築し、失敗時に古い結果は返さない。CLI 単発は常に再走査。
3. budget-mib は既定64、16〜512、idle-sec は idle 限定で既定60、5〜3600。off への予算指定は拒否。固定長ブロックで追加し、確保済みスロット1個48 B、ブロック64 B、保持文字列ごとに 32 + 2×UTF-16長 を8 B境界に切上げて事前加算。超過する追加は行わず、索引参照を破棄、同じ走査を最後まで続け scan / budget、子を終了。以降その接続では再構築を抑止し、release または fresh で再試行。status にも budget を表示する。
4. 親が利用可能物理メモリを起動前、待機中5秒ごと、応答時に確認。512 MiB 未満または取得失敗なら保持を止める。待機中は即終了。要求中は中断せず応答後に解放。低下中の新規要求は off 相当、reason=pressure、回復後は再構築可能。応答後に解放した場合はその結果の世代を返し、次の status は0。これは保持の抑制で、走査自体の OOM 保証ではない。
5. idle の期限は検索応答後から測り、status は延長しない。要求受付とタイマーを直列化し、検索中に期限で終了させない。release は冪等。EOF、親終了、子異常も処理。子の stdin 閉鎖で終了、親側は通常終了を2秒待って残存時は自分の子だけ終了して待機。子異常は worker_error、次の要求で復帰。親の異常終了時は子もパイプ切断を監視して走査を打ち切る。

### 変更ジャーナルによる更新

- 対象はローカル NTFS で USN ジャーナルが有効な場合。ボリュームを FILE_TRAVERSE で開き、FSCTL_READ_UNPRIVILEGED_USN_JOURNAL で読む。管理者権限は不要。ハンドルは要求ごとに閉じる。この読み方ではファイル名が空なので、親ディレクトリの参照番号だけを使い、内容は必ずディスクから読み直す。
- 索引は列挙したディレクトリごとに、パス、参照番号、適用した .gitignore 規則、項目の範囲を持つ。予算には1ディレクトリ200 B と .gitignore 本文を加算する。参照番号は列挙と同じハンドルから取る。
- ジャーナル位置はディスクを読む前に取得する。走査中の変更は次の要求で再度検出する。
- 記録の親が索引内にあれば、そのディレクトリを読み直す。索引内のディレクトリ自身の記録（改名、移動、削除など）があれば、同じパスが別物になり得るため配下も読み直す。.gitignore か .git の有無が変われば、規則が変わる範囲を読み直す。除外したディレクトリの中の変更は無視する。
- 次の場合は全体を再構築して build を返す: ジャーナルの一巡・作り直し・読取失敗、root 自身の変化、root より上のパスか規則の変化、root がリポジトリかどうかの変化、読めないディレクトリの出現、予算超過。
- bytes はディレクトリ項目の値。書込み中のファイルや、別名のハードリンクから書き込んだファイルでは、単発走査と同じく古い値になり得る。

## ディスク掃除用の追加機能

M1 後に [usage の設計](design_usage.md) を独立して実装する。find/map の bytes は従来どおり論理長。追加のファイルハンドル取得は usage の単発実行に限定する。

## MCP

`dirsizer-agent mcp --root <dir>` は stdio の MCP サーバー。セッション、worker、索引、入力の上限は serve と同じ。オプションも同じだが、cache の既定だけ idle。AI は数秒間隔で検索を繰り返すため、単発の走査より索引の保持が有利。クライアントへの登録は利用者が行う。

- ツールは find_files / project_map / cache_status / release_cache。引数は serve の find / map / status / release から op を除いたもの、結果は同じ JSON を text で1個返す。同じ内容を structuredContent で重ねて返さない。日本語のファイル名はエスケープしない。書込み、削除、任意コマンド実行は公開しない。
- 版は 2026-07-28。要求ごとの _meta の protocolVersion と clientCapabilities を必須とし、server/discover に応答する。未対応の版は -32022。
- initialize で始まるクライアントには 2025-11-25 / 2025-06-18 / 2024-11-05 で応じる。一括要求（batch）への対応が必須の 2025-03-26 は対象外で、2024-11-05 を提示する。
- 引数の誤りと code 1 / 2 は isError=true のツール結果とし、AI が修正できるようにする。code 3（部分結果）は isError=false。未知のツール、形式の誤りは JSON-RPC エラー。
- 要求は1件ずつ処理する。notifications/cancelled は処理後に読むことになるので無視する。進捗通知はない。
- 標準出力には MCP のメッセージだけを書く。起動失敗は標準エラーと終了値で示す。
- 公式 SDK は使わず、System.Text.Json だけで実装する。必要なのは4種類の要求だけで、AOT と起動時間への影響を避けられる。

## 後続判断

MVP は単発 find/map。第2段階で serve と保持制御、第3段階で下記の MCP。書込み、削除、任意コマンド実行は公開しない。

ディスク再利用は、idle 後の再走査が実測で支配的な場合に限って試作。OS のスワップとは別に、ユーザー別・ルート別の読み取り専用スナップショットを小分けに読み、完全性、世代、期限、削除手段を設計する。鮮度を保証できない場合は明示指定のみ。全文検索、read_batch、recent、USN 差分は独立した拡張。パス再検証、読取上限、内容を返す権限、差分欠落時の復旧を各仕様で決めるまで v1 に含めない。
