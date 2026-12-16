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
    /// <summary>前の文章を置く系列。候補は 1 番から。</summary>
    private const int ContextSequence = 0;

    private readonly Tokenizer _tokenizer = new(index);
    private readonly ContextWindow _window = new();
    private List<int> _context = [];
    private float[] _contextLogits = [];

    /// <summary>途中の 1 候補。</summary>
    private sealed class Candidate(int sequence, IReadOnlyList<ReadingState> states, float[] logits)
    {
        public readonly int Sequence = sequence;
        public IReadOnlyList<ReadingState> States = states;
        public float[] Logits = logits;
        public readonly List<(int Token, float Probability)> Tokens = [];
        public int Length;
        public float Confidence = 1;
        /// <summary>打った読みを使い切ったトークン数 (まだなら 0) と、そのときに先まで分かっていた読み。</summary>
        public int DoneAt;
        public string Tail = "";
        public bool Finished;
    }

    /// <param name="reading">打ちかけの読み (ひらがな)。空なら、前の文章の計算だけを先に済ませる。</param>
    /// <param name="cancelled">新しい依頼が来たか。true になったら途中でやめて null を返す。</param>
    public IReadOnlyList<Prediction>? Predict(string context, string reading, PredictOptions options, Func<bool>? cancelled = null)
    {
        if (!Prepare(_window.Next(context), cancelled)) return null;
        if (reading.Length == 0) return [];
        var candidates = Generate(reading, options, cancelled);
        if (candidates is null) return null;
        var predictions = new List<Prediction>();
        foreach (var c in candidates)
            if (Cut(c, reading, options) is { } p && !predictions.Any(q => q.Text == p.Text)) predictions.Add(p);
        predictions.Sort((a, b) => b.Confidence.CompareTo(a.Confidence));
        return predictions;
    }

    /// <summary>前の文章を計算しておく。前回と同じ先頭は計算し直さない。</summary>
    private bool Prepare(string context, Func<bool>? cancelled)
    {
        var tokens = _tokenizer.Encode(context);
        // 候補の分の空きを残す。文の数は呼ぶ側が決めるので、ここでは溢れるときだけ古い方を捨てる
        var limit = model.ContextSize - MaxCount * MaxTokens;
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

    private List<Candidate>? Generate(string reading, PredictOptions options, Func<bool>? cancelled)
    {
        var start = _context.Count;
        IReadOnlyList<ReadingState> initial = [new(reading, "", "")];
        // 最初のトークンを変えて Count 個に分ける。2 つ目からのトークンは、一番確率の高いものを選び続ける
        var firsts = Choices(new Candidate(0, initial, _contextLogits), Math.Clamp(options.Count, 1, MaxCount));
        var candidates = new List<Candidate>();
        for (var i = 0; i < firsts.Count; i++)
        {
            var c = new Candidate(ContextSequence + 1 + i, initial, _contextLogits);
            model.Fork(ContextSequence, c.Sequence);
            Append(c, firsts[i], options);
            candidates.Add(c);
        }
        for (var step = 0; step < MaxTokens - 1; step++)
        {
            var running = candidates.FindAll(c => !c.Finished);
            if (running.Count == 0) break;
            if (cancelled?.Invoke() == true) return null;
            var logits = model.Decode([.. running.Select(c => new Feed(c.Tokens[^1].Token, start + step, c.Sequence, true))]);
            for (var i = 0; i < running.Count; i++)
            {
                running[i].Logits = logits[i];
                if (Choices(running[i], 1) is [var choice]) Append(running[i], choice, options);
                else running[i].Finished = true;
            }
        }
        return candidates;
    }

    private readonly record struct Choice(int Token, float Probability, IReadOnlyList<ReadingState>? States);

    /// <summary>次のトークンを確率の高い順に count 個。読みが残っていれば、読みに合うものの中での確率にする。</summary>
    private List<Choice> Choices(Candidate c, int count)
    {
        if (c.DoneAt > 0)
        {
            var best = IndexOfMax(c.Logits);
            // 文の終わり・改行など、文字にできないものが一番なら、そこで終わる
            return index.Text(best) is null ? [] : [new(best, Probability(c.Logits, best), null)];
        }
        var allowed = index.Step(c.States);
        if (allowed.Count == 0) return [];
        // 語の途中なら、続きの漢字は決まっている。決まっているからではなく、モデルが続くと見込む確率で数える (元 + 華 のような外れに自信を持たない)
        var forced = c.States.All(s => s.Surface.Length > 0);
        // トークンの確率と、そのトークンをこう読む確率の積
        var scored = allowed.Select(x => (Token: x.Key, States: x.Value, Score: c.Logits[x.Key] + x.Value.Max(s => s.Weight))).OrderByDescending(x => x.Score).ToList();
        var top = scored[0].Score;
        var sum = scored.Sum(x => Math.Exp(x.Score - top));
        return [.. scored.Take(count).Select(x => new Choice(x.Token, forced ? Probability(c.Logits, x.Token) : (float)(Math.Exp(x.Score - top) / sum), x.States))];
    }

    private void Append(Candidate c, Choice choice, PredictOptions options)
    {
        var text = index.Text(choice.Token)!;
        c.Tokens.Add((choice.Token, choice.Probability));
        c.Length += text.Length;
        c.Confidence *= choice.Probability;
        if (choice.States is { } states)
        {
            if (states.FirstOrDefault(s => s.Done) is { Rest: not null } done) (c.DoneAt, c.Tail) = (c.Tokens.Count, done.Tail);
            else c.States = states;
        }
        else if (text.AsSpan().ContainsAny(SentenceEnds)) c.Finished = true;
        // 確信度は下がるだけなので、下限を割ったら、この先は計算しても使わない
        if (c.Length >= options.MaxLength || c.Confidence < options.MinConfidence) c.Finished = true;
    }

    private static readonly System.Buffers.SearchValues<char> SentenceEnds = System.Buffers.SearchValues.Create("。、！？!?\n」』）)");

    /// <summary>確信度が足りる一番長い所で切る。</summary>
    private Prediction? Cut(Candidate c, string typed, PredictOptions options)
    {
        if (c.DoneAt == 0) return null;
        Prediction? result = null;
        var (text, reading, confidence, readable) = ("", typed + c.Tail, 1f, true);
        for (var i = 0; i < c.Tokens.Count; i++)
        {
            var (token, probability) = c.Tokens[i];
            confidence *= probability;
            if (confidence < options.MinConfidence) break;
            text += index.Text(token);
            if (i + 1 > c.DoneAt)
            {
                readable &= index.ReadingOf(token) is not null;
                if (readable) reading += index.ReadingOf(token);
            }
            if (i + 1 >= c.DoneAt && text.Length <= options.MaxLength && reading.Length - typed.Length >= options.MinSaving) result = new(text, reading, confidence);
        }
        return result;
    }

    /// <summary>評価用: 表示する所で切らずに、選んだトークンと確率をそのまま返す。</summary>
    internal IReadOnlyList<(string Text, float Probability)> Trace(string context, string reading, PredictOptions options)
    {
        Prepare(context, null);
        var c = Generate(reading, options, null)!;
        return c.Count == 0 ? [] : [.. c[0].Tokens.Select(t => (index.Text(t.Token)!, t.Probability))];
    }

    private static int IndexOfMax(ReadOnlySpan<float> x)
    {
        var best = 0;
        for (var i = 1; i < x.Length; i++) if (x[i] > x[best]) best = i;
        return best;
    }

    /// <summary>語彙全体の中での確率。</summary>
    private static float Probability(ReadOnlySpan<float> logits, int token)
    {
        var max = logits[IndexOfMax(logits)];
        double sum = 0;
        // 一番より e^-20 倍以下のものは、全部足しても結果が変わらないので飛ばす
        foreach (var x in logits) if (x > max - 20) sum += Math.Exp(x - max);
        return (float)(Math.Exp(logits[token] - max) / sum);
    }
}
