# Nextoken

日本語の打ちかけの読みと前の文章から、続きを予測するエンジン。IME から子プロセスとして起動して使う。
文章は外に送らず、GPU も要らない。

```console
> nextoken predict "お世話になっております。明日の会議は10時からです。" よろ
表示: よろしくお願い
```

## 用意

Git Bash で次を実行すると、`publish/` に実行ファイルとモデルができる。

```sh
./setup.sh
```

約 1 GB を取ってきて (版とハッシュは固定)、約 290 MB のファイルを `publish/data` に作る。終わったら `publish/data/downloads` は消してよい。
.NET SDK 10 以上と、Visual Studio の「C++ によるデスクトップ開発」(Native AOT に使う) が要る。

Linux では、[llama.cpp](https://github.com/ggml-org/llama.cpp) の `b11719` を共有ライブラリとしてビルドし、`LLAMA_DIR=<フォルダー> ./setup.sh` で渡す。

```sh
cmake -B build -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON -DGGML_NATIVE=OFF -DGGML_BACKEND_DL=ON -DGGML_CPU_ALL_VARIANTS=ON
cmake --build build   # ライブラリは build/bin にできる
```

## 仕組み

1. 前の文章をモデル (llm-jp-3-440m、4 bit) に入れる。前回と同じ所は計算し直さない。
2. 打ちかけの読みと合うトークンだけから、次を選ぶ。`よろ` なら `よろしく`・`宜しく`・`夜`+… が残る。珍しい読みほど選ばれにくくする。
3. 読みを使い切ったら、あとは自由に続ける。
4. 確率の高い続きを 4 本まで同時に伸ばし、読みが同じもの (`方が` と `ほうが`) の確率をまとめて確信度とする。
5. 確信度が下限 (既定 40%) 以上の、一番長い読みを選ぶ。出す文字は、その読みで一番確率の高い書き方。
6. IME が覚えている語句も、前の文章に続く確率と確定した回数から、当たる割合を見積もって同じ下限で比べる。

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

依頼に `"phrases":[{"text":"宜しくどうぞ","reading":"よろしくどうぞ","count":2}]` を付けると、覚えている語句 (先頭の 3 つまで) のうち前の文章に合うものが候補に加わる。`count` は確定した回数。前の文章が空のときは、この語句だけから選ぶ。

## 性能

6 分野の文章 918 か所で、次の文節の読みを 1〜3 文字打ったところ (前の 10 文を文脈にする)。
表示は予測を出した割合、的中は出した予測が実際の続きと合っていた割合。

| 確信度の下限 | 表示 | 的中 |
|---|---|---|
| 30% | 53.1% | 58.9% |
| 40% | 42.0% | 69.1% |
| 50% | 33.7% | 76.7% |

覚えている語句は、同じ人が書き続けた状況をまねた 2,058 か所 (打った読みで始まる語句を覚えている所だけ) で調べた。

| | 表示 | 的中 |
|---|---|---|
| 予測だけ | 34.1% | 67.6% |
| 予測が無ければ、一番使った語句を出す | 100% | 26.5% |
| 語句も同じ下限で比べる | 37.4% | 65.3% |

読みの重みは、これと重ならない 846 か所で決めた。

2 スレッド・AVX2 のサーバーでの時間 (下限 40%)。メモリは約 415 MB。

| | 中央値 | 95% |
|---|---|---|
| 続けて打ったとき | 60 ms | 104 ms |
| 続けて打ったとき (覚えている語句が 3 つまであるとき) | 94 ms | 152 ms |
| 別の文章に移った直後 | 177 ms | 681 ms |

## テスト

```sh
dotnet run --project tests/Nextoken.Tests
```

## ライセンス

コードは MIT。`setup` が取ってくるものは [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
