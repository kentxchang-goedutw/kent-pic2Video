using System.Windows.Media;

namespace Pic2Video;

/// <summary>字幕自動換行；換行後仍放不下時逐步縮小字體。</summary>
public static class SubtitleLayout
{
    const double MaxWidth = 0.92, MaxHeight = 0.8, LineHeight = 1.45;
    const string NoLineStart = "，。、！？；：）」』】》…,.!?;:)]}%";

    static readonly GlyphTypeface Font = new(new Uri(Payload.Font));

    public static (List<string> Lines, int FontSize) Fit(string text, int fontSize, int width, int height)
    {
        while (true)
        {
            var lines = Wrap(text, width * MaxWidth / fontSize);
            if (lines.Count * fontSize * LineHeight <= height * MaxHeight || fontSize <= 10) return (lines, fontSize);
            fontSize = Math.Max(10, (int)(fontSize * 0.95));
        }
    }

    static double Measure(string text) =>
        text.EnumerateRunes().Sum(r => Font.CharacterToGlyphMap.TryGetValue(r.Value, out var glyph) ? Font.AdvanceWidths[glyph] : 1);

    /// <param name="limit">每行寬度，以字體大小為單位。</param>
    static List<string> Wrap(string text, double limit)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var word in Split(text, limit))
        {
            if (line != "" && Measure((line + word).TrimEnd()) > limit)
            {
                lines.Add(line.TrimEnd());
                line = "";
            }
            line += line == "" ? word.TrimStart() : word;
        }
        if (line.Trim() != "") lines.Add(line.TrimEnd());
        return lines;
    }

    /// <summary>切成不可再斷開的單位：英文單字（含後方空白）、單一中文字；標點跟隨前一個字。</summary>
    static List<string> Split(string text, double limit)
    {
        var units = new List<string>();
        var joinNext = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var c = rune.ToString();
            var isWord = rune.Value < 0x2E80 && !char.IsWhiteSpace(c[0]);
            var attach = units.Count > 0 && (joinNext && isWord || char.IsWhiteSpace(c[0]) || NoLineStart.Contains(c));
            // 單字本身就超過一行時只好從中間斷開
            if (attach && Measure((units[^1] + c).TrimEnd()) <= limit) units[^1] += c;
            else units.Add(c);
            joinNext = isWord;
        }
        return units;
    }
}
