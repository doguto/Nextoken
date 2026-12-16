using System.Text;
using Nextoken.Readings;

namespace Nextoken;

/// <summary>文章をトークンに分ける (SentencePiece の Unigram: 対数確率の和が最大の分け方)。</summary>
internal sealed class Tokenizer
{
    private const int Bos = 1;
    /// <summary>語彙に無い文字をバイトに分けるときの対数確率。どの語よりも不利にする。</summary>
    private const float ByteScore = -30;

    private readonly Dictionary<string, int> _pieces = [];
    private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _lookup;
    private readonly float[] _scores;
    private readonly int[] _bytes = new int[256];
    private readonly int _longest;

    public Tokenizer(TokenIndex index)
    {
        _scores = index.Scores;
        for (var i = 0; i < index.Pieces.Length; i++)
        {
            var p = index.Pieces[i];
            if (p.Length == 6 && p.StartsWith("<0x", StringComparison.Ordinal)) _bytes[Convert.ToInt32(p[3..5], 16)] = i;
            else if (p.Length > 0 && p[0] != '<')
            {
                _pieces[p] = i;
                _longest = Math.Max(_longest, p.Length);
            }
        }
        _longest = Math.Min(_longest, 16);
        _lookup = _pieces.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public List<int> Encode(string text)
    {
        var s = "▁" + text.Replace(' ', '▁');
        var best = new (float Score, int Start, int Token)[s.Length + 1];
        for (var end = 1; end <= s.Length; end++)
        {
            best[end] = (float.NegativeInfinity, 0, -1);
            for (var start = Math.Max(0, end - _longest); start < end; start++)
                if (_lookup.TryGetValue(s.AsSpan(start, end - start), out var token) && best[start].Score + _scores[token] is var score && score > best[end].Score)
                    best[end] = (score, start, token);
            // サロゲートペアは 2 文字で 1 つ
            var width = end > 1 && char.IsLowSurrogate(s[end - 1]) && char.IsHighSurrogate(s[end - 2]) ? 2 : 1;
            if (best[end].Token < 0) best[end] = (best[end - width].Score + ByteScore, end - width, -1);
        }
        var tokens = new List<int>();
        for (var end = s.Length; end > 0; end = best[end].Start)
        {
            if (best[end].Token >= 0) tokens.Add(best[end].Token);
            else tokens.AddRange(Encoding.UTF8.GetBytes(s[best[end].Start..end]).Reverse().Select(b => _bytes[b]));
        }
        tokens.Add(Bos);
        tokens.Reverse();
        return tokens;
    }
}
