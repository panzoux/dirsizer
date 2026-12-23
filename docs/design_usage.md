# usage — ディスク掃除に向けた容量調査

[Agent 設計](design_agent.md) の M1 後に加えた単発・読取専用 CLI。実装と実機試験の記録は [作業票 D01〜D04](agent_tasks.md) を参照。

```powershell
dirsizer-agent usage --root . --sort allocated --limit 20
dirsizer-agent usage --root .\artifacts --sort logical
```

## 表示と集計範囲

root、limit、出力上限、終了値は M1 と共通。sort は allocated（既定）または logical。指定ルートの直下ディレクトリごとに全子孫を合計し、直下ファイルはまとめて "." 行にする。直下ファイルがなければ "." は省略。空ディレクトリも返す。大きい順、同値なら M1 のパス順。さらに調べるときは該当ディレクトリを root に指定。削除、整理、内容読取は行わない。

掃除対象になる .git、bin、obj、node_modules、artifacts、dist も含める。M1 の root 検証と reparse point 非追跡は維持し、除外した reparse point 数を別途表示。対象は初版ではローカル NTFS の無名データストリーム。非対応ボリュームは code=1、reason=unsupported_volume。アクセスできない子は code=3。キャッシュ、既存容量ツール、MFT 走査、serve の契約は変更しない。

### JSON

M1 の共通外枠に totals、skippedReparse、sort を追加。totals は全範囲の集計で limit に影響されない。items の各行は path と以下の値を持つ。totals には path を含めない。64 bit 整数、加算は checked。オーバーフローは code=1、reason=overflow、totals=null。その他の致命的エラーも totals=null。

|項目|意味|
|---|---|
|files|列挙したファイルのパス数|
|logicalBytes|各パスの論理長の合計。ハードリンクも名前ごとに数える|
|allocatedBytes|集計範囲内で同じファイル実体を一度だけ数えた、取得済みの割り当てバイト合計|
|sharedBytes|allocatedBytes のうちリンク数が2以上の実体の分。範囲外リンクもあり得る|
|singleLinkBytes|allocatedBytes − sharedBytes。単一リンクの掃除候補を比較する参考値|
|unknownFiles|割り当て、リンク数、必要な ID のいずれかを確定できず割り当て集計から外したパス数|

unknownFiles > 0 または skipped > 0 は code=3、reason=partial。取得済み分だけを表示し、不明分を0バイトと解釈しない。skipped は読めなかったディレクトリ数。skippedReparse は意図的除外で単独では partial にしない。行をまたぐハードリンクは各行で1回、totals 全体で1回。**行合計は totals と一致しない場合がある。** 割り当て量にはディレクトリ管理領域、代替データストリーム、ボリュームの管理情報等を含めない。重複除去、スナップショット、開いたままのファイルなどの影響もある。削除後に空く容量は保証しない。

## D01 取得規則

- `IUsageProbe.Read(string extendedPath)` は論理長、割り当て量、リンク数、必要時の実体 ID と失敗種別を返す。同期処理で同時に保持するファイルハンドルは1個。FILE_READ_ATTRIBUTES、共有 read/write/delete、OPEN_EXISTING、FILE_FLAG_OPEN_REPARSE_POINT で開く。ハンドルの属性を再確認し、リンク化・ディレクトリ化した項目は集計せず partial。通常のオープン失敗では列挙時の論理長のみを使い unknownFiles を加算。
- 同一ハンドルで [FILE_STANDARD_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_standard_info) の EndOfFile、AllocationSize、NumberOfLinks を読む。通常ファイルは AllocationSize、圧縮またはスパース属性なら [FILE_COMPRESSION_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_compression_info) の CompressedFileSize を採用。クラスタ単位への手動丸めはしない。0 は有効。負値、リンク数0、API 失敗は不明扱い。属性別の実機照合を D04 で行い、不一致の方式は解決まで合格にしない。
- 複数リンクだけ [FILE_ID_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_info) の VolumeSerialNumber と128 bit FileId をキーにする。ID 取得失敗時にパスを代用しない。走査中の追加・削除を含む結果は時点保証なし。同一 ID の観測値が矛盾した場合は先の値を維持し後のパスを不明とする。

## D02 メモリと試験

直下のグループを1個ずつ完走し、上位 K 行と全体用の複数リンク辞書を保持。辞書の値に最後に集計したグループ番号を持ち、同じグループ内では再加算しない。"." は全直下ファイルを一括処理する。単一リンクは辞書不要。辞書は初期上限100,000実体、超過時は未登録の複数リンクだけ不明扱い。試験では上限を注入する。これは全メモリの上限を保証しない。

偽 probe の入力と期待値（単位 B）。a と b は直下ディレクトリ。

|パス|論理長|割り当て|リンク|
|---|---:|---:|---|
|a/tiny|1|4096|1|
|a/h1、a/h2、b/h3|各100|各4096|同一 ID、3|
|b/sparse|1048576|8192|1|
|b/empty|0|0|1|

|行|files|logicalBytes|allocatedBytes|sharedBytes|singleLinkBytes|
|---|---:|---:|---:|---:|---:|
|a|3|201|8192|4096|4096|
|b|3|1048676|12288|4096|8192|
|totals|6|1048877|16384|4096|12288|

既定順は b, a。limit=1 でも totals は同じ。追加で a/failed（論理7、取得失敗）を入れると論理合計1048884、割り当て合計16384、unknownFiles=1、code=3。b/h3 を対象外へ移しても a の sharedBytes は4096。リンク辞書上限0では3パス不明、割り当て合計12288。圧縮の偽値では AllocationSize と CompressedFileSize を違う値にして分岐を検証。

## D04 実機合格条件

artifacts 配下の固有テスト木だけに、空、小容量、通常、圧縮、穴のあるスパース、ハードリンク3名、obj 内ファイルを用意。通常ファイルは別実装のハンドル照会、圧縮・スパースは [GetCompressedFileSizeW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getcompressedfilesizew) で比較する。値を4096に固定しない。複数リンクは一つずつテスト用の名前を外して再測定し、最後の1名で sharedBytes から singleLinkBytes に移ることを確認。既存ファイルには触れない。実機で作れない条件は理由を付けて BLOCKED とし、対応環境の結果を待つ。M1 と同じ木で find/map に追加 probe が0回であることも検証する。
