using Nextoken.Llama;
using Nextoken.Personal;
using Nextoken.Readings;

namespace Nextoken;

/// <param name="Text">打った読みの分も含む、予測した文字。</param>
/// <param name="Reading">Text の読み。途中から分からないときは、分かる所まで (打った読みは必ず含む)。</param>
/// <param name="Confidence">確信度 (0〜1)。選んだトークンの確率の積。</param>
internal sealed record Prediction(string Text, string Reading, float Confidence);

/// <param name="MinConfidence">確信度がこれ未満の予測は返さない。長く続けるほど下がるので、続きの長さもこれで決まる。</param>
/// <param name="MinSaving">打たずに済む読みがこれ未満の予測は返さない。</param>
/// <param name="MaxLength">予測の最大の文字数。</param>
internal sealed record PredictOptions(int Count = 1, float MinConfidence = 0.4f, int MinSaving = 2, int MaxLength = 20)
{
    /// <summary>
    /// 候補 1 つの確信度の下限。1 つだけ出すときは MinConfidence。いくつか出すときは、合計が MinConfidence に届けばよいので、1 つずつはその 1/4 でよい
    /// (「今日は」と「今日の」のように、どちらかではあるが決まらない場面で出せる)。
    /// </summary>
    public float Floor => Math.Min(Count > 1 ? MinConfidence / 4 : MinConfidence, HintConfidence > 0 ? HintConfidence : 1);

    /// <summary>下限に届く候補が無いとき、一番確かな 1 つがこれに届けば返す。0 なら返さない。</summary>
    public float HintConfidence { get; init; }

    public bool IsHint(IReadOnlyList<Prediction> predictions) => predictions is [var only] && only.Confidence < MinConfidence;
}

/// <summary>前の文章と、打ちかけの読みから、続きを予測する。1 つのスレッドから使う。</summary>
internal sealed class Predictor(LanguageModel model, TokenIndex index, History? history = null)
{
    public const int MaxCount = 5;
    /// <summary>1 つの予測のトークン数の上限。</summary>
    private const int MaxTokens = 9;
    /// <summary>同時に伸ばす続きの数。</summary>
    private const int Width = 4;
    /// <summary>1 本から先へ枝分かれさせる数。</summary>
    private const int Branches = 8;
    /// <summary>下限のこの割合より確率の低い続きは伸ばさない。</summary>
    private const float MinShare = 0.1f;

    private static readonly System.Buffers.SearchValues<char> SentenceEnds = System.Buffers.SearchValues.Create("。、！？!?\n」』）)");

    private readonly Tokenizer _tokenizer = new(index);
    private readonly ContextWindow _window = new();
    private readonly Continuations _continuations = new(model);
    private readonly Ranker? _ranker = history is null ? null : Ranker.Load();
    /// <summary>最近返した候補の読み。確定したと知らされたときに、履歴に付ける。</summary>
    private readonly Dictionary<string, string> _recent = [];

    /// <summary>続きの 1 つ。Full は読み (分からないトークンは文字のまま)、Known は最初から分かっている所までの読み。</summary>
    internal sealed record Node(Node? Parent, int Token, IReadOnlyList<ReadingState>? States, string Text, string Full, string Known, float Probability)
    {
        /// <summary>打った読みを使い切ったか。</summary>
        public bool Done => States is null;
        public bool Readable { get; init; } = true;
        public bool Ended { get; init; }
    }

    /// <param name="reading">打ちかけの読み (ひらがな)。空なら、前の文章の計算だけを先に済ませる。</param>
    /// <param name="cancelled">新しい依頼が来たか。true になったら途中でやめて null を返す。</param>
    /// <param name="phrases">IME が覚えている、読みが reading で始まる語句。</param>
    public IReadOnlyList<Prediction>? Predict(string context, string reading, PredictOptions options, Func<bool>? cancelled = null, IReadOnlyList<Phrase>? phrases = null)
    {
        if (!Prepare(_window.Next(context), cancelled)) return null;
        if (reading.Length == 0) return [];
        if (history is not null) return Personal(context, reading, options, cancelled, phrases);
        // 手がかりの無い予測は、ほとんど当たらない。覚えている語句だけにする
        if ((string.IsNullOrWhiteSpace(context) ? [] : Search(reading, options, cancelled)) is not { } nodes) return null;
        if (phrases is not { Count: > 0 }) return Choose(nodes, reading, options);
        if (cancelled?.Invoke() == true) return null;
        return Choose(nodes, reading, options, Suit(phrases, reading, options));
    }

    /// <summary>モデルの候補と、その人の履歴の語句を、当たる確率で並べて選ぶ。</summary>
    private List<Prediction>? Personal(string context, string typed, PredictOptions options, Func<bool>? cancelled, IReadOnlyList<Phrase>? phrases)
    {
        // 履歴で当たりやすいと分かれば上がるので、1 つだけ出すときも、低めの下限で集める
        var wide = options with { Count = Math.Max(2, options.Count) };
        if (Search(typed, wide, cancelled) is not { } nodes) return null;
        history!.Refresh();
        var chosen = Choose(Rank(Confidences(nodes, typed, wide), context, typed, wide, phrases), options);
        if (_recent.Count > 200) _recent.Clear();
        foreach (var (full, prediction) in chosen)
        {
            // 読みが分からないトークンも、かななら文字がそのまま読み。漢字や英字が残っていれば、分からない
            var known = full.TrimEnd(History.Punctuation);
            _recent[prediction.Text] = known.All(c => c is >= 'ぁ' and <= 'ん' or 'ー') ? known : "";
        }
        return [.. chosen.Select(c => c.Prediction)];
    }

    internal List<(string Full, Prediction Prediction)> Rank(List<(string Full, Prediction Prediction)> model, string context, string typed, PredictOptions options, IReadOnlyList<Phrase>? phrases)
    {
        var matches = history!.Find(context, typed, options.MinSaving, options.MaxLength);
        var used = matches.Phrases.ToDictionary(p => p.Reading);
        // IME に登録した語など、履歴に無い語句。前の文字は分からない
        foreach (var p in phrases ?? [])
            if (p.Text.Length <= options.MaxLength && p.Reading.StartsWith(typed, StringComparison.Ordinal) && p.Reading.Length - typed.Length >= options.MinSaving) used.TryAdd(p.Reading, new(p.Text, p.Reading, p.Count, 0, 0));
        var known = model.ToDictionary(m => m.Full, m => m.Prediction);
        var result = new List<(string, Prediction)>();
        foreach (var full in known.Keys.Union(used.Keys))
        {
            var prediction = known.GetValueOrDefault(full);
            var phrase = used.GetValueOrDefault(full);
            // 同じ読みの、途中までのモデルの候補 (今日の → 今日の予定は)
            var start = known.Where(k => full.StartsWith(k.Key, StringComparison.Ordinal)).Select(k => k.Value.Confidence).DefaultIfEmpty().Max();
            ReadOnlySpan<double> features =
            [
                Math.Log((prediction?.Confidence ?? 0) + 0.005), Math.Log(start + 0.005),
                Math.Log(phrase.Count + 0.3), Math.Log((phrase.Count + 0.1) / (matches.Count + 2)),
                Math.Log((phrase.Near + 0.05) / (matches.Near + 1)), Math.Log(matches.Near + 1),
                Math.Log((phrase.Far + 0.02) / (matches.Far + 1)), Math.Log(matches.Far + 1),
                full.Length - typed.Length, Math.Min(3, typed.Length),
            ];
            // その人が使ったことのある書き方があれば、それで出す (良い・よい)
            var (text, reading) = prediction is null || phrase.Count > 1 && !history.Uses(prediction.Text, full) ? (phrase.Text, full) : (prediction.Text, prediction.Reading);
            result.Add((full, new(text, reading, _ranker!.Score(features))));
        }
        return result;
    }

    /// <summary>確定した文節を履歴に覚える。</summary>
    public void Learn(Learning learning)
    {
        if (history is null || learning.Before is null || learning.Clauses is null) return;
        history.Learn(learning.Before, [.. learning.Clauses.Select(c => (c.Text, c.Predicted ? _recent.GetValueOrDefault(c.Text, "") : c.Reading))]);
    }

    public void Forget(string text) => history?.Forget(text);

    /// <summary>前の文章を計算しておく。前回と同じ先頭は計算し直さない。</summary>
    private bool Prepare(string context, Func<bool>? cancelled)
    {
        var tokens = _tokenizer.Encode(context);
        // 候補の分の空きを残す。文の数は呼ぶ側が決めるので、ここでは溢れるときだけ古い方を捨てる
        var limit = model.ContextSize - Continuations.Sequences;
        if (tokens.Count > limit) tokens = [tokens[0], .. tokens[^(limit / 2)..]];
        return _continuations.Prepare(tokens, cancelled);
    }

    /// <summary>確率の高い続きを Width 本まで同時に伸ばし、途中で見つけた、打った読みを使い切ったものを全部返す。</summary>
    private List<Node>? Search(string reading, PredictOptions options, Func<bool>? cancelled)
    {
        var found = new List<Node>();
        List<(Node Node, Continuations.Entry At)> beam = [(new(null, -1, [new(reading, "", "")], "", reading, reading, 1), _continuations.Root!)];
        for (var step = 0; step < MaxTokens; step++)
        {
            var children = beam.SelectMany(b => Expand(b.Node, b.At.Logits, reading), (b, child) => (Node: child, b.At)).ToList();
            found.AddRange(children.Select(c => c.Node).Where(c => c.Done));
            var next = children.Where(c => !c.Node.Ended && c.Node.Text.Length < options.MaxLength && c.Node.Probability >= options.MinConfidence * MinShare)
                .OrderByDescending(c => c.Node.Probability).Take(Width).ToList();
            // 読みの続きの確率は、伸ばしているものの合計を超えない。下限に届かないなら、この先は計算しても使わない
            if (step == MaxTokens - 1 || next.Sum(c => c.Node.Probability) < options.Floor) break;
            if (cancelled?.Invoke() == true) return null;
            beam = [.. next.Select(c => c.Node).Zip(_continuations.Extend(next.Select(c => (c.At, c.Node.Token))))];
        }
        return found;
    }

    /// <summary>次のトークンを確率の高い順に。読みが残っていれば、読みに合うものの中での確率にする。</summary>
    private IEnumerable<Node> Expand(Node node, float[] logits, string typed)
    {
        if (node.Done)
        {
            foreach (var (token, probability) in Best(logits))
            {
                // 文の終わり・改行など、文字にできないもの
                if (index.Text(token) is not { } text) continue;
                var known = index.ReadingOf(token);
                yield return new(node, token, null, node.Text + text, node.Full + (known ?? text), node.Readable ? node.Known + known : node.Known, node.Probability * probability)
                {
                    Readable = node.Readable && known is not null,
                    Ended = text.AsSpan().ContainsAny(SentenceEnds),
                };
            }
            yield break;
        }
        var allowed = index.Step(node.States!);
        if (allowed.Count == 0) yield break;
        // 語の途中なら、続きの漢字は決まっている。決まっているからではなく、モデルが続くと見込む確率で数える (元 + 華 のような外れに自信を持たない)
        var forced = node.States!.All(s => s.Surface.Length > 0);
        // トークンの確率と、そのトークンをこう読む確率の積
        var scored = allowed.Select(x => (Token: x.Key, States: x.Value, Score: logits[x.Key] + x.Value.Max(s => s.Weight))).OrderByDescending(x => x.Score).ToList();
        var top = scored[0].Score;
        var sum = scored.Sum(x => Math.Exp(x.Score - top));
        foreach (var (token, states, score) in scored.Take(Branches))
        {
            var probability = node.Probability * (forced ? Probability(logits, token) : (float)(Math.Exp(score - top) / sum));
            var text = node.Text + index.Text(token);
            yield return states.Where(s => s.Done).Select(s => s.Tail).FirstOrDefault() is { } tail
                ? new(node, token, null, text, typed + tail, typed + tail, probability)
                : new(node, token, states, text, typed, typed, probability);
        }
    }

    /// <summary>
    /// 読みごとに確率をまとめて、下限に届く一番長い読みを選ぶ。書き方やトークンの切れ目が違うだけの続き (方が・ほうが) で確率が割れて、どれも下限に届かないのを防ぐ。
    /// 出す文字は、その読みの中で一番確率の高いもの。
    /// </summary>
    /// <param name="phrases">IME が覚えている語句のうち、前の文章に合うもの。</param>
    internal static List<Prediction> Choose(List<Node> nodes, string typed, PredictOptions options, List<Prediction>? phrases = null)
    {
        var readings = Confidences(nodes, typed, options);
        // 覚えている語句は、モデルの一番長い候補より確かなときか、その続きになるときだけ先頭にする
        if (phrases is not { Count: > 0 }) return [.. Choose(readings, options).Select(c => c.Prediction)];
        var best = phrases.MaxBy(p => p.Confidence)!;
        var top = readings.Where(r => r.Prediction.Confidence >= options.MinConfidence).OrderByDescending(r => (r.Full.Length, r.Prediction.Confidence)).FirstOrDefault();
        var first = best.Confidence >= options.MinConfidence && (top.Full is null || (Related(top.Full, best.Reading) ? best.Reading.Length > top.Full.Length : best.Confidence > top.Prediction.Confidence)) ? best.Reading : top.Full;
        return [.. Choose([.. readings, .. phrases.Select(p => (p.Reading, p))], options, first).Select(c => c.Prediction)];
    }

    /// <param name="first">先頭にする候補の読み。null なら、1 つだけで下限に届くものの中で一番長いもの。</param>
    private static List<(string Full, Prediction Prediction)> Choose(List<(string Full, Prediction Prediction)> candidates, PredictOptions options, string? first = null)
    {
        var rest = candidates.Where(c => c.Prediction.Confidence >= options.Floor).ToList();
        var chosen = new List<(string Full, Prediction Prediction)>();
        var sure = rest.Where(c => first is null ? c.Prediction.Confidence >= options.MinConfidence : c.Full == first).OrderByDescending(c => (c.Full.Length, c.Prediction.Confidence)).Take(1).ToList();
        while (chosen.Count < Math.Clamp(options.Count, 1, MaxCount) && rest.Count > 0)
        {
            // 残りは、確信度の高い順
            var next = chosen.Count == 0 && sure is [var s] ? s : rest.MaxBy(c => (c.Prediction.Confidence, c.Full.Length));
            chosen.Add(next);
            // 選んだものの途中や続きは、別の候補にしない
            rest.RemoveAll(c => Related(c.Full, next.Full));
        }
        if (chosen.Sum(c => c.Prediction.Confidence) >= options.MinConfidence) return chosen;
        // 下限に届かないときは、確信度の高い順に選んでいるので、先頭が一番確か
        return options.HintConfidence > 0 && chosen is [var best, ..] && best.Prediction.Confidence >= options.HintConfidence ? [best] : [];
    }

    private static bool Related(string a, string b) => a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);

    /// <summary>
    /// 覚えている語句のうち、前の文章に合うもの。モデルが見込む確率だけだと自分の言い回しは低く出るので、確定した回数と合わせて、実際に当たる割合に直す。
    /// 係数は、同じ人が書き続けた状況をまねた 2,058 か所で決めた (ロジスティック回帰)。
    /// </summary>
    private List<Prediction> Suit(IReadOnlyList<Phrase> phrases, string typed, PredictOptions options)
    {
        var usable = phrases.Where(p => p.Text.Length > 0 && p.Text.Length <= options.MaxLength && p.Reading.StartsWith(typed, StringComparison.Ordinal) && p.Reading.Length - typed.Length >= options.MinSaving)
            .Take(MaxPhrases).ToList();
        var fits = Fit([.. usable.Select(p => p.Text)], typed);
        return [.. usable.Zip(fits, (p, f) => new Prediction(p.Text, p.Reading, (float)(1 / (1 + Math.Exp(-(0.18 * f.Constrained + 0.43 * f.Free + 0.34 * Math.Log(Math.Max(1, p.Count)) + 0.78))))))
            .Where(p => p.Confidence >= options.Floor)];
    }

    private static List<(string Full, Prediction Prediction)> Confidences(List<Node> nodes, string typed, PredictOptions options)
    {
        var result = new List<(string, Prediction)>();
        foreach (var group in nodes.GroupBy(n => n.Full))
        {
            var full = group.Key;
            if (full.Length - typed.Length < options.MinSaving) continue;
            var confidence = 0f;
            // この読みに初めて届いた所だけを足す (その先は、届いた所の確率に含まれている)
            foreach (var n in nodes)
                if (n.Full.StartsWith(full, StringComparison.Ordinal) && !(n.Parent is { Done: true } parent && parent.Full.StartsWith(full, StringComparison.Ordinal))) confidence += n.Probability;
            if (confidence < options.Floor) continue;
            var shown = group.GroupBy(n => n.Text).Where(g => g.Key.Length <= options.MaxLength).MaxBy(g => g.Sum(n => n.Probability));
            if (shown is not null) result.Add((full, new(shown.Key, shown.First().Known, Math.Min(1, confidence))));
        }
        return result;
    }

    /// <summary>IME が覚えている語句を、今の文章でモデルが見込む確率。</summary>
    /// <param name="Constrained">打った読みに合うものの中での、読みを使い切るまでの確率 (対数)。</param>
    /// <param name="Free">その先の確率 (対数)。</param>
    internal readonly record struct PhraseFit(double Constrained, double Free, int ConstrainedTokens, int FreeTokens);

    /// <summary>1 回に見る語句の数。</summary>
    public const int MaxPhrases = 3;

    /// <summary>語句 1 つに使うトークンの上限。長い語句は、先頭だけで見る。</summary>
    private const int MaxPhraseTokens = 8;

    /// <summary>前の文章を流した後に呼ぶ。語句のトークンは分かっているので、全部まとめて 1 回で流す。</summary>
    internal List<PhraseFit> Fit(IReadOnlyList<string> phrases, string typed)
    {
        var tokens = phrases.Select(p => _tokenizer.Encode(p).Skip(1).SkipWhile(t => index.Pieces[t] == "▁").Take(MaxPhraseTokens).ToList()).ToList();
        // 最後のトークンの次の確率は要らない
        var paths = _continuations.Follow([.. tokens.Select(t => t[..Math.Max(0, t.Count - 1)])]);
        return [.. tokens.Zip(paths, (phrase, path) => Fit(phrase, path, typed))];
    }

    private PhraseFit Fit(List<int> phrase, List<Continuations.Entry> path, string typed)
    {
        IReadOnlyList<ReadingState>? states = [new(typed, "", "")];
        var (constrained, free, constrainedTokens, freeTokens) = (0.0, 0.0, 0, 0);
        for (var j = 0; j < phrase.Count; j++)
        {
            if (states is null)
            {
                free += Math.Log(Math.Max(Probability(path[j].Logits, phrase[j]), 1e-12));
                freeTokens++;
                continue;
            }
            (var probability, states) = Match(path[j].Logits, states, phrase[j]);
            constrained += Math.Log(Math.Max(probability, 1e-12));
            constrainedTokens++;
        }
        return new(constrained, free, constrainedTokens, freeTokens);
    }

    /// <summary>読みで縛ったときに token を選ぶ確率と、その後の読み (使い切ったか、索引に無い読み方なら null)。</summary>
    private (double Probability, IReadOnlyList<ReadingState>? Next) Match(float[] logits, IReadOnlyList<ReadingState> states, int token)
    {
        var allowed = index.Step(states);
        var top = allowed.Count == 0 ? logits[token] : Math.Max(logits[token], allowed.Max(x => logits[x.Key] + x.Value.Max(s => s.Weight)));
        var sum = allowed.Sum(x => Math.Exp(logits[x.Key] + x.Value.Max(s => s.Weight) - top));
        if (!allowed.TryGetValue(token, out var next)) return (Math.Exp(logits[token] - top) / (sum + Math.Exp(logits[token] - top)), null);
        var probability = states.All(s => s.Surface.Length > 0) ? Probability(logits, token) : Math.Exp(logits[token] + next.Max(s => s.Weight) - top) / sum;
        return (probability, next.Any(s => s.Done) ? null : next);
    }

    /// <summary>評価用: 下限に届く読みを、短い順に全部返す。</summary>
    internal IReadOnlyList<Prediction> Trace(string context, string reading, PredictOptions options)
    {
        Prepare(context, null);
        return [.. Confidences(Search(reading, options, null)!, reading, options).OrderBy(x => x.Full.Length).Select(x => x.Prediction)];
    }

    private static int IndexOfMax(ReadOnlySpan<float> x)
    {
        var best = 0;
        for (var i = 1; i < x.Length; i++) if (x[i] > x[best]) best = i;
        return best;
    }

    /// <summary>語彙全体の中で、確率の高いトークンを Branches 個。</summary>
    private static List<(int Token, float Probability)> Best(float[] logits)
    {
        var top = new PriorityQueue<int, float>(Branches + 1);
        for (var i = 0; i < logits.Length; i++)
        {
            if (top.Count < Branches) top.Enqueue(i, logits[i]);
            else if (top.TryPeek(out _, out var least) && logits[i] > least) top.EnqueueDequeue(i, logits[i]);
        }
        var max = logits[IndexOfMax(logits)];
        var sum = Sum(logits, max);
        return [.. top.UnorderedItems.Select(x => (x.Element, (float)(Math.Exp(x.Priority - max) / sum)))];
    }

    /// <summary>語彙全体の中での確率。</summary>
    private static float Probability(ReadOnlySpan<float> logits, int token)
    {
        var max = logits[IndexOfMax(logits)];
        return (float)(Math.Exp(logits[token] - max) / Sum(logits, max));
    }

    private static double Sum(ReadOnlySpan<float> logits, float max)
    {
        double sum = 0;
        // 一番より e^-20 倍以下のものは、全部足しても結果が変わらないので飛ばす
        foreach (var x in logits) if (x > max - 20) sum += Math.Exp(x - max);
        return sum;
    }
}
