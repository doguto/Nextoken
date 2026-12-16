namespace Nextoken.Readings;

internal static class Kana
{
    public static bool IsHiragana(char c) => c is >= 'ぁ' and <= 'ゖ' or 'ー';

    public static bool IsKana(char c) => c is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヶ' or 'ー';

    public static bool IsKanji(char c) => c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿' or '々' or '〆';

    public static bool IsJapanese(char c) => IsKana(c) || IsKanji(c);

    public static char ToHiragana(char c) => c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : c;

    public static string ToHiragana(string s) => string.Create(s.Length, s, static (span, s) =>
    {
        for (var i = 0; i < s.Length; i++) span[i] = ToHiragana(s[i]);
    });
}
