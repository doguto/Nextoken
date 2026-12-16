# Nextoken

日本語の打ちかけの読みと前の文章から、続きを予測するエンジン。IME から子プロセスとして起動して使う。
文章は外に送らず、GPU も要らない。

```console
> nextoken predict "お世話になっております。明日の会議は10時からです。" よろ
表示: よろしくお願い
```

## 用意

```powershell
dotnet publish src/Nextoken -c Release -r win-x64 -o publish
.\publish\nextoken.exe setup
```

`setup` は約 1 GB を取ってきて (版とハッシュは固定)、`publish\data` に約 290 MB のファイルを作る。終わったら `data\downloads` は消してよい。
Native AOT のビルドには、Visual Studio の「C++ によるデスクトップ開発」が要る。Actions の成果物 `nextoken-win-x64` を使えば、ビルドは要らない。

Linux では、[llama.cpp](https://github.com/ggml-org/llama.cpp) の `b11719` を共有ライブラリとしてビルドし、`setup --llama <フォルダー>` で渡す。

```sh
cmake -B build -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON -DGGML_NATIVE=OFF -DGGML_BACKEND_DL=ON -DGGML_CPU_ALL_VARIANTS=ON
cmake --build build   # ライブラリは build/bin にできる
```

## 仕組み

1. 前の文章をモデル (llm-jp-3-440m、4 bit) に入れる。前回と同じ所は計算し直さない。
2. 打ちかけの読みと合うトークンだけから、次を選ぶ。`よろ` なら `よろしく`・`宜しく`・`夜`+… が残る。珍しい読みほど選ばれにくくする。
3. 読みを使い切ったら、あとは自由に続ける。
4. 選んだトークンの確率を掛けたものを確信度とし、下限 (既定 40%) 以上の一番長い所で切る。

| 場所 | 中身 |
|---|---|
| `src/Nextoken/Predictor.cs` | 予測の本体 |
| `src/Nextoken/ContextWindow.cs` | 前の文章のどこからを渡すか |
| `src/Nextoken/Readings/` | 読みの辞書と索引 |
| `src/Nextoken/Llama/` | llama.cpp の呼び出し |
| `src/Nextoken/Server.cs` | IME とのやりとり |
| `src/Nextoken/Setup/` | モデルの変換と用意 |

## やりとり

`nextoken serve` は、標準入出力で 1 行 1 つの JSON をやりとりする。標準入力が閉じたら終わる。

```json
{"protocol":1}
{"id":1,"context":"お世話になっております。","reading":"よろ","count":1,"minConfidence":0.4}
{"id":1,"predictions":[{"text":"よろしくお願い","reading":"よろしくおねがい","confidence":0.46}]}
```

新しい依頼が届いたら、終わっていない前の依頼には答えない。`reading` を空にすると、前の文章の計算だけを先に済ませる。

## 性能

6 分野の文章 4,589 か所で、次の文節の読みを 1〜3 文字打ったところ (前の 3 文を文脈にする)。
表示は予測を出した割合、的中は出した予測が実際の続きと合っていた割合。

| 確信度の下限 | 表示 | 的中 |
|---|---|---|
| 30% | 42.3% | 62.5% |
| 40% | 33.5% | 72.2% |
| 50% | 26.6% | 79.4% |
| 70% | 16.6% | 89.8% |

読みの重みは、これと重ならない 846 か所で決めた。

2 スレッド・AVX2 のサーバーでの時間 (下限 40%)。メモリは約 415 MB。

| | 中央値 | 95% |
|---|---|---|
| 続けて打ったとき | 22 ms | 49 ms |
| 別の文章に移った直後 | 125 ms | 264 ms |

## テスト

```sh
dotnet run --project tests/Nextoken.Tests
```

## ライセンス

コードは MIT。`setup` が取ってくるものは [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
