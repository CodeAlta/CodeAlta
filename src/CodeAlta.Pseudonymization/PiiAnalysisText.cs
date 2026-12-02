using System.Globalization;
using System.Text;

namespace CodeAlta.Pseudonymization;

// A tool can return UTF-8 Latin letters decoded as Latin-1 or Windows-1252 ("nÃ©e").
// Recognizers see the letters, but replacement spans always refer back to the untouched tool output.
internal readonly struct PiiAnalysisText
{
    internal const CompareOptions NameComparison = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    private readonly List<int>? _repairedEnds;
    public string Text { get; }
    public bool HasRepairs => _repairedEnds is not null;

    private PiiAnalysisText(string text, List<int>? repairedEnds) => (Text, _repairedEnds) = (text, repairedEnds);

    public static PiiAnalysisText Original(string text) => new(text, null);

    public PiiSpan ToOriginal(PiiSpan span)
    {
        if (_repairedEnds is null) return span;
        var start = OriginalOffset(span.Start, _repairedEnds);
        return span with { Start = start, Length = OriginalOffset(span.End, _repairedEnds) - start };
    }

    // Each repair ending at or before this offset consumed one extra character of the original.
    private static int OriginalOffset(int offset, List<int> ends)
    {
        var index = ends.BinarySearch(offset);
        return offset + (index < 0 ? ~index : index + 1);
    }

    public static string LookupValue(string entity, string value) =>
        PiiEntities.IsNamed(entity) ? Repair(value, trackOffsets: false).Text : value;

    public static PiiAnalysisText From(string text) => Repair(text, trackOffsets: true);

    private static PiiAnalysisText Repair(string text, bool trackOffsets)
    {
        StringBuilder? repaired = null;
        List<int>? ends = null;
        var copied = 0;
        for (var index = text.IndexOf('Ã'); index >= 0 && index + 1 < text.Length; index = text.IndexOf('Ã', index + 1))
        {
            var next = text[index + 1];
            // Windows-1252 renders bytes 80..9F as punctuation rather than C1 control characters.
            var continuation = next is >= '\x80' and <= '\xBF' ? next - 0x80
                : "€\u0081‚ƒ„…†‡ˆ‰Š‹Œ\u008DŽ\u008F\u0090‘’“”•–—˜™š›œ\u009DžŸ".IndexOf(next);
            if (continuation < 0) continue;

            repaired ??= new StringBuilder(text.Length);
            repaired.Append(text, copied, index - copied).Append((char)(0xC0 + continuation));
            if (trackOffsets) (ends ??= []).Add(repaired.Length);
            copied = index + 2;
        }

        return new(repaired?.Append(text, copied, text.Length - copied).ToString() ?? text, ends);
    }
}
