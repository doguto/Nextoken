// モデル無しで確かめられる所のテスト。dotnet run --project tests/Nextoken.Tests
using Nextoken;
using Nextoken.Readings;

var failed = 0;

void Equal<T>(T expected, T actual, string name)
{
    if (EqualityComparer<T>.Default.Equals(expected, actual)) return;
    failed++;
    Console.WriteLine($"失敗 {name}: 期待 {expected}、実際 {actual}");
}

string Readings(ReadingDictionary d, string text) => string.Join(",", d.Of(text).Select(r => r.Text));

// 読みの辞書
var dictionary = new ReadingDictionary();
dictionary.Add("今日", "きょう", 3000);
dictionary.Add("今", "いま", 3000);
dictionary.Add("日", "ひ", 3000);
dictionary.Add("伺い", "うかがい", 5000);
dictionary.Add("確認", "かくにん", 3000);
Equal("きょう", Readings(dictionary, "今日"), "辞書にある語は、漢字ごとの読み (いまひ) にしない");
Equal("うかが", Readings(dictionary, "伺"), "活用語の漢字だけの読み");
Equal("かくにんを", Readings(dictionary, "確認を"), "語とかなをつなぐ");
Equal("ゆーざー", Readings(dictionary, "ユーザー"), "カタカナ");
Equal("", Readings(dictionary, "ABC"), "日本語でない");

// 読みの索引。日 は 今 の後にだけ続く
string[] pieces = ["<unk>", "今", "日", "は", "今日", "確認", "▁", "<0x41>"];
var index = new TokenIndex(pieces, new float[pieces.Length], [null, "いま", "ひ", "は", "きょう", "かくにん", null, null],
[
    new("いま", 1, "", 0), new("きのう", 1, "日", -2), new("ひ", 2, "", 0), new("は", 3, "", 0), new("きょう", 4, "", 0), new("かくにん", 5, "", 0),
]);
string Step(params ReadingState[] states) => string.Join(" ", index.Step(states).OrderBy(x => x.Key).SelectMany(x => x.Value.Select(s => $"{pieces[x.Key]}:{s.Rest}/{s.Surface}/{s.Tail}")));
Equal("今日://う", Step(new ReadingState("きょ", "", "")), "読みの途中まで打った");
Equal("今日:は//", Step(new ReadingState("きょうは", "", "")), "読みが残る");
Equal("今:/日/う", Step(new ReadingState("きの", "", "")), "トークンをまたぐ語");
Equal("日://う", Step(new ReadingState("", "日", "う")), "またいだ語の続きは決まっている");
Equal("", Step(new ReadingState("ぬ", "", "")), "合うトークンが無い");
Equal(null, index.Text(6), "空白は予測に使わない");

var file = Path.GetTempFileName();
index.Save(file);
var loaded = TokenIndex.Load(file);
File.Delete(file);
Equal(index.EntryCount, loaded.EntryCount, "保存して読む");
Equal("かくにん", loaded.ReadingOf(5), "保存して読む: 読み");

// トークンに分ける
Equal("1 6 4 3", string.Join(" ", new Tokenizer(index).Encode("今日は")), "丸ごとのトークンを使う");
Equal("1 6 7", string.Join(" ", new Tokenizer(index).Encode("A")), "語彙に無い文字はバイトに分ける");

// 読みごとに確率をまとめて選ぶ
Predictor.Node Node(Predictor.Node? parent, string written, string reading, float probability) => new(parent, 0, null, written, reading, reading, probability);
var (kanji, kana) = (Node(null, "方が", "ほうが", 0.3f), Node(null, "ほうが", "ほうが", 0.25f));
string Choose(int count, params Predictor.Node[] nodes) => string.Join(" ", Predictor.Choose([.. nodes], "ほ", new(count, 0.4f)).Select(p => $"{p.Text}:{p.Confidence:F2}"));
Equal("方が:0.55", Choose(1, kanji, kana), "書き方が違うだけなら、確率をまとめて、高い方の書き方で出す");
Equal("方が:0.55", Choose(1, kanji, kana, Node(kanji, "方がいい", "ほうがいい", 0.2f)), "続きの確率は二重に数えない");
Equal("ほうがいい:0.45", Choose(1, kanji, kana, Node(kanji, "方がいい", "ほうがいい", 0.22f), Node(kana, "ほうがいい", "ほうがいい", 0.23f)), "下限に届く一番長い読み");
Equal("", Choose(1, kanji), "下限に届かない");
Equal("方が:0.55 星が:0.15", Choose(3, kanji, kana, Node(null, "星が", "ほしが", 0.15f), Node(null, "他が", "ほかが", 0.05f)), "いくつか出すときは、2 つ目からは下限の 1/4 でよい");
Equal("星が:0.25 他が:0.20", Choose(3, Node(null, "他が", "ほかが", 0.2f), Node(null, "星が", "ほしが", 0.25f)), "合計が下限に届けば出す");
Equal("", Choose(3, Node(null, "他が", "ほかが", 0.15f), Node(null, "星が", "ほしが", 0.2f)), "合計も届かない");
Equal("", Choose(1, Node(null, "他が", "ほかが", 0.2f), Node(null, "星が", "ほしが", 0.25f)), "1 つだけ出すときは、1 つで届くものだけ");
string With(params Prediction[] phrases) => string.Join(" ", Predictor.Choose([kanji, kana], "ほ", new(1, 0.4f), [.. phrases]).Select(p => p.Text));
Equal("星が", With(new Prediction("星が", "ほしが", 0.6f)), "覚えている語句の方が確かなら、それを出す");
Equal("方が", With(new Prediction("星が", "ほしが", 0.5f)), "モデルの予測の方が確か");
Equal("方が早い", With(new Prediction("方が早い", "ほうがはやい", 0.45f)), "予測の続きになる語句なら、長い方");

// 前の文章の範囲
var window = new ContextWindow();
var text = string.Concat(Enumerable.Range(1, 12).Select(i => $"これは{i}番目の文です。"));
var first = window.Next(text);
Equal(true, first.StartsWith("これは3番目", StringComparison.Ordinal), "最後の 10 文だけ渡す");
Equal(first + "続きです。", window.Next(text + "続きです。"), "続けて打っている間は、先頭を変えない");
Equal(first + "続きです。次", window.Next("12番目の文です。続きです。次"), "短い文章が来ても、前回の続きなら先頭を補う");
Equal("別の文章に移りました。", window.Next("別の文章に移りました。"), "別の文章");
Equal("", window.Next(""), "空");

Console.WriteLine(failed == 0 ? "すべて成功" : $"{failed} 件失敗");
return failed;
