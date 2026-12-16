namespace Nextoken;

/// <summary>
/// モデルに渡す前の文章の範囲を決める。先頭が変わると全部計算し直しになるので、前回渡した文章の続きなら、同じ先頭から渡す。
/// </summary>
internal sealed class ContextWindow
{
    /// <summary>渡す文の数。評価では 6〜10 文で精度が頭打ちになった。</summary>
    public const int Sentences = 10;
    /// <summary>続けて打っている間は、ここまで伸びるのを許してから <see cref="Sentences"/> に縮める (1 文ごとに先頭を動かさない)。</summary>
    private const int MaxSentences = 20;
    /// <summary>句点の無い文章でも、これより長くは渡さない。</summary>
    private const int MaxLength = 800;
    /// <summary>同じ文章の続きとみなすのに要る、重なりの文字数。</summary>
    private const int MinOverlap = 8;

    private string _previous = "";

    public string Next(string text)
    {
        var joined = Join(text);
        if (joined is null || joined.Length > MaxLength || Start(joined, MaxSentences) > 0)
        {
            var from = text.Length > MaxLength / 2 ? text[^(MaxLength / 2)..] : text;
            joined = from[Start(from, Sentences)..];
        }
        return _previous = joined;
    }

    /// <summary>text が前回の文章の続き (末尾が少し消えたものも) なら、前回の先頭から text の終わりまで。続きでなければ null。</summary>
    private string? Join(string text)
    {
        if (_previous.Length < MinOverlap || text.Length < MinOverlap) return null;
        // text の方が前から始まっている
        var at = text.LastIndexOf(_previous[..MinOverlap], StringComparison.Ordinal);
        if (at >= 0) return text[at..];
        // IME が、確定した直後だけ短い文章を渡すことがある。前回の文章の途中から始まっていれば、足りない先頭を補う
        at = _previous.LastIndexOf(text[..MinOverlap], StringComparison.Ordinal);
        if (at < 0) return null;
        var rest = _previous.AsSpan(at);
        return rest.StartsWith(text) || text.AsSpan().StartsWith(rest) ? string.Concat(_previous.AsSpan(0, at), text) : null;
    }

    /// <summary>最後の sentences 文が始まる位置。</summary>
    private static int Start(string text, int sentences)
    {
        var found = 0;
        // 最後の文字は、終わった文の句点でも打ちかけの文でも、最後の文に含める
        for (var i = text.Length - 2; i >= 0; i--)
            if (text[i] is '。' or '！' or '？' or '!' or '?' or '\n' && text[i + 1] is not ('。' or '！' or '？' or '!' or '?' or '\n' or '」' or '』' or '）') && ++found == sentences) return i + 1;
        return 0;
    }
}
