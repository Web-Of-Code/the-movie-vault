using System.Globalization;
using System.Text;

namespace Vault.Core;

public static class TitleText
{
    /// <summary>
    /// A comparison key for titles: lower case, no accents, no apostrophes, "&amp;" as "and",
    /// every other run of punctuation or spaces as one space. "X-Men: The Last Stand" and
    /// "X-Men.The.Last.Stand" both become "x men the last stand".
    /// </summary>
    public static string Normalize(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        string decomposed = title.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        bool pendingSpace = false;
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            if (c is '\'' or '’' or '‘' or '`')
                continue;
            if (c == '&')
            {
                AppendWord(builder, "and", ref pendingSpace);
                pendingSpace = true;
                continue;
            }
            if (char.IsLetterOrDigit(c))
            {
                if (pendingSpace && builder.Length > 0)
                    builder.Append(' ');
                pendingSpace = false;
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                pendingSpace = true;
            }
        }
        return builder.ToString();
    }

    private static void AppendWord(StringBuilder builder, string word, ref bool pendingSpace)
    {
        if (builder.Length > 0)
            builder.Append(' ');
        builder.Append(word);
        pendingSpace = false;
    }
}
