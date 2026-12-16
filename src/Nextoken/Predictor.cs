using System.Runtime.InteropServices;
using Nextoken.Llama;
using Nextoken.Readings;

namespace Nextoken;

/// <param name="Text">打った読みの分も含む、予測した文字。</param>
/// <param name="Reading">Text の読み。途中から分からないときは、分かる所まで (打った読みは必ず含む)。</param>
/// <param name="Confidence">確信度 (0〜1)。選んだトークンの確率の積。</param>
internal sealed record Prediction(string Text, string Reading, float Confidence);

/// <param name="MinConfidence">確信度がこれ未満の予測は返さない。長く続けるほど下がるので、続きの長さもこれで決まる。</param>
/// <param name="MinSaving">打たずに済む読みがこれ未満の予測は返さない。</param>
/// <param name="MaxLength">予測の最大の文字数。</param>
internal sealed record PredictOptions(int Count = 1, float MinConfidence = 0.4f, int MinSaving = 2, int MaxLength = 20);

/// <summary>前の文章と、打ちかけの読みから、続きを予測する。1 つのスレッドから使う。</summary>
internal sealed class Predictor(LanguageModel model, TokenIndex index)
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
    /// <summary>モデルに要る系列の数。</summary>
    public const int Sequences = 1 + Width * 2;
    /// <summary>前の文章を置く系列。候補は 1 番から。</summary>
    private const int ContextSequence = 0;

    private static readonly System.Buffers.SearchValues<char> SentenceEnds = System.Buffers.SearchValues.Create("。、！？!?\n」』）)");

    private readonly Tokenizer _tokenizer = new(index);
    private readonly ContextWindow _window = new();
    private List<int> _context = [];
    private float[] _contextLogits = [];

    /// <summary>続きの 1 つ。Full は読み (分からないトークンは文字のまま)、Known は最初から分かっている所までの読み。</summary>
    internal sealed record Node(Node? Parent, int Token, int Sequence, IReadOnlyList<ReadingState>? States, string Text, string Full, string Known, float Probability)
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
        // 手がかりの無い予測は、ほとんど当たらない。覚えている語句だけにする
        if ((string.IsNullOrWhiteSpace(context) ? [] : Search(reading, options, cancelled)) is not { } nodes) return null;
        if (phrases is not { Count: > 0 }) return Choose(nodes, reading, options);
        if (cancelled?.Invoke() == true) return null;
        return Choose(nodes, reading, options, Suit(phrases, reading, options));
    }

    /// <summary>前の文章を計算しておく。前回と同じ先頭は計算し直さない。</summary>
    private bool Prepare(string context, Func<bool>? cancelled)
    {
        var tokens = _tokenizer.Encode(context);
        // 候補の分の空きを残す。文の数は呼ぶ側が決めるので、ここでは溢れるときだけ古い方を捨てる
        var limit = model.ContextSize - Width * 2 * MaxTokens;
        if (tokens.Count > limit) tokens = [tokens[0], .. tokens[^(limit / 2)..]];
        var same = 0;
        while (same < Math.Min(tokens.Count, _context.Count) && tokens[same] == _context[same]) same++;
        if (same == tokens.Count && same == _context.Count && _contextLogits.Length > 0) return true;
        // 最後のトークンの確率が要るので、全部同じでも最後の 1 つは流し直す
        same = Math.Min(same, tokens.Count - 1);
        model.Remove(ContextSequence, same);
        _context = tokens[..same];
        _contextLogits = [];
        // 長い文章の途中でもやめられるように、小分けに流す
        const int Chunk = 32;
        for (var i = same; i < tokens.Count; i += Chunk)
        {
            if (cancelled?.Invoke() == true) return false;
            var end = Math.Min(tokens.Count, i + Chunk);
            var feeds = new Feed[end - i];
            for (var j = i; j < end; j++) feeds[j - i] = new(tokens[j], j, ContextSequence, j == tokens.Count - 1);
            if (model.Decode(feeds) is [var logits]) _contextLogits = logits;
            _context = tokens[..end];
        }
        return true;
    }

    /// <summary>確率の高い続きを Width 本まで同時に伸ばし、途中で見つけた、打った読みを使い切ったものを全部返す。</summary>
    private List<Node>? Search(string reading, PredictOptions options, Func<bool>? cancelled)
    {
        try
        {
            return Extend(reading, options, cancelled);
        }
        finally
        {
            // 残しておくと、前の文章が変わっても古い分が空かず、作業領域が足りなくなる
            for (var i = 1; i < Sequences; i++) model.Remove(ContextSequence + i, 0);
        }
    }

    private List<Node>? Extend(string reading, PredictOptions options, Func<bool>? cancelled)
    {
        var start = _context.Count;
        var found = new List<Node>();
        List<(Node Node, float[] Logits)> beam = [(new(null, -1, ContextSequence, [new(reading, "", "")], "", reading, reading, 1), _contextLogits)];
        for (var step = 0; step < MaxTokens; step++)
        {
            var children = new List<Node>();
            foreach (var (node, logits) in beam) children.AddRange(Expand(node, logits, reading));
            found.AddRange(children.Where(c => c.Done));
            var next = children.Where(c => !c.Ended && c.Text.Length < options.MaxLength && c.Probability >= options.MinConfidence * MinShare)
                .OrderByDescending(c => c.Probability).Take(Width).ToList();
            // 読みの続きの確率は、伸ばしているものの合計を超えない。下限に届かないなら、この先は計算しても使わない
            if (step == MaxTokens - 1 || next.Sum(c => c.Probability) < options.MinConfidence) break;
            if (cancelled?.Invoke() == true) return null;
            // 同じ親から何本も伸びるので、系列を 2 組持って交互に使う
            var first = ContextSequence + 1 + step % 2 * Width;
            next = [.. next.Select((c, i) => c with { Sequence = first + i })];
            foreach (var c in next) model.Fork(c.Parent!.Sequence, c.Sequence);
            var results = model.Decode([.. next.Select(c => new Feed(c.Token, start + step, c.Sequence, true))]);
            beam = [.. next.Zip(results)];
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
                yield return new(node, token, 0, null, node.Text + text, node.Full + (known ?? text), node.Readable ? node.Known + known : node.Known, node.Probability * probability)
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
                ? new(node, token, 0, null, text, typed + tail, typed + tail, probability)
                : new(node, token, 0, states, text, typed, typed, probability);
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
        var chosen = new List<Prediction>();
        while (chosen.Count < Math.Clamp(options.Count, 1, MaxCount) && (readings.Count > 0 || phrases is { Count: > 0 }))
        {
            (string Full, Prediction Prediction)? best = readings.Count == 0 ? null
                : chosen.Count == 0 ? readings.MaxBy(r => (r.Full.Length, r.Prediction.Confidence)) : readings.MaxBy(r => (r.Prediction.Confidence, r.Full.Length));
            if (phrases?.MaxBy(p => p.Confidence) is { } phrase && (best is not { } b ||
                (Related(b.Full, phrase.Reading) ? phrase.Reading.Length > b.Full.Length : phrase.Confidence > b.Prediction.Confidence))) best = (phrase.Reading, phrase);
            var (full, prediction) = best!.Value;
            chosen.Add(prediction);
            // 選んだものの途中や続きは、別の候補にしない
            readings.RemoveAll(r => Related(r.Full, full));
            phrases?.RemoveAll(p => Related(p.Reading, full));
        }
        return chosen;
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
            .Where(p => p.Confidence >= options.MinConfidence)];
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
            if (confidence < options.MinConfidence) continue;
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
    private const int MaxPhrases = 3;

    /// <summary>語句 1 つに使うトークンの上限。長い語句は、先頭だけで見る。</summary>
    private const int MaxPhraseTokens = 8;

    /// <summary>前の文章を流した後に呼ぶ。語句のトークンは分かっているので、全部まとめて 1 回で流す。</summary>
    internal List<PhraseFit> Fit(IReadOnlyList<string> phrases, string typed)
    {
        var tokens = phrases.Select(p => _tokenizer.Encode(p).Skip(1).SkipWhile(t => index.Pieces[t] == "▁").Take(MaxPhraseTokens).ToList()).ToList();
        var feeds = new List<Feed>();
        for (var i = 0; i < tokens.Count; i++)
        {
            model.Fork(ContextSequence, ContextSequence + 1 + i);
            for (var j = 0; j < tokens[i].Count - 1; j++) feeds.Add(new(tokens[i][j], _context.Count + j, ContextSequence + 1 + i, true));
        }
        try
        {
            var logits = feeds.Count > 0 ? model.Decode(CollectionsMarshal.AsSpan(feeds)) : [];
            var at = 0;
            var result = new List<PhraseFit>();
            foreach (var phrase in tokens)
            {
                IReadOnlyList<ReadingState>? states = [new(typed, "", "")];
                var (constrained, free, constrainedTokens, freeTokens) = (0.0, 0.0, 0, 0);
                for (var j = 0; j < phrase.Count; j++)
                {
                    var x = j == 0 ? _contextLogits : logits[at + j - 1];
                    if (states is null)
                    {
                        free += Math.Log(Math.Max(Probability(x, phrase[j]), 1e-12));
                        freeTokens++;
                        continue;
                    }
                    var (probability, next) = Match(x, states, phrase[j]);
                    constrained += Math.Log(Math.Max(probability, 1e-12));
                    constrainedTokens++;
                    states = next;
                }
                at += Math.Max(0, phrase.Count - 1);
                result.Add(new(constrained, free, constrainedTokens, freeTokens));
            }
            return result;
        }
        finally
        {
            for (var i = 0; i < tokens.Count; i++) model.Remove(ContextSequence + 1 + i, 0);
        }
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
