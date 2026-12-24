using System.Text;
using System.Text.RegularExpressions;

namespace SonosDesk.Core.Services;

// Masks swear words in song texts before they are shown to others: "Hurensohn" becomes "H*******n".
// Only whole words from the list are touched, so names and harmless words that merely contain one stay as they are.
// Ambiguous words (names, or harmless in another language) are left out on purpose.
public static partial class ProfanityFilter
{
    public static string? Mask(string? text) =>
        string.IsNullOrEmpty(text)
            ? text
            : Words().Replace(text.Normalize(NormalizationForm.FormC), static m => $"{m.Value[0]}{new string('*', m.Length - 2)}{m.Value[^1]}");

    private const string German =
        @"hurens(?:ohn|öhn|oehn)\p{L}*|huren?|hurenkind(?:er)?|fick(?:en|t|er|st|e)?|(?:ver|ge|ab|durch)+fick\p{L}*|fotzen?"
        + @"|arschl(?:och|öch|oech)\p{L}*|arsch(?:es|geigen?)?|ärsche|wi(?:chs|x)(?:ern?|e|en|t)|schlampen?|nutten?|missgeburt(?:en)?"
        + @"|spast(?:i|is|en)?|schwuchteln?|\p{L}*schei(?:ß|ẞ|ss)\p{L}*|beschissen\p{L}*|drecks(?:au|äue|ack|äcke)|miststücke?|kanaken?|neger[ns]?";

    private const string English =
        @"\p{L}*fuck\p{L}*|(?:bull)?shit(?:s|ty|ting|head|heads|hole|show)?|bitch(?:es|y|in|ing)?|cunts?|assholes?|dickheads?"
        + @"|nigg(?:as?|az|ers?)|faggots?|whores?|sluts?|wankers?|twats?|bastard(?:e|en|s)?";

    private const string Others =
        @"putain|salopes?|connards?|connasses?|encul(?:és?|er)|merde"
        + @"|put[ao]s?|mierda|cabr(?:ón|on|ones)|pendej[oa]s?|gilipollas"
        + @"|cazzo|stronz[oaie]|puttan[ae]|vaffanculo|merda"
        + @"|klootzak(?:ken)?|kutwijf|godverdomme"
        + @"|\p{L}*kurw\p{L}*|chuj\p{L}*|\p{L}*pierdol\p{L}*|jeban\p{L}*"
        + @"|бля(?:дь|ть|ди)?|(?:на|по)?ху[йяёе]\p{L}*|пизд\p{L}*|сук[аи]|[её]бан\p{L}*|ебать|мудак\p{L}*";

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:" + German + "|" + English + "|" + Others + @")(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Words();
}
