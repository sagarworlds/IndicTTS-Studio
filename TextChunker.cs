using System.Globalization;
using System.Text;

namespace IndicF5.Net;

/// <summary>
/// Splits input text into chunks that fit a UTF-8 byte budget, preferring sentence boundaries,
/// then clause punctuation, then word boundaries.
/// </summary>
public static class TextChunker
{
    private static readonly char[] SentenceEnders = { '।', '॥', '.', '?', '!', '…' };
    private static readonly char[] ClauseBreaks = { ',', ';', ':', '—', '–', '،' };
    private const string ClosingChars = "\"')]}”’»";

    public static List<string> Chunk(string text, int maxBytes)
    {
        var units = new List<string>();

        foreach (var rawLine in text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None))
        {
            string line = CollapseWhitespace(rawLine);
            if (line.Length == 0)
                continue;

            foreach (var sentence in SplitSentences(line))
                AddUnits(sentence, maxBytes, units);
        }

        var chunks = new List<string>();
        var current = new StringBuilder();
        int currentBytes = 0;

        foreach (var unit in units)
        {
            int unitBytes = ByteCount(unit);
            if (currentBytes > 0 && currentBytes + 1 + unitBytes > maxBytes)
            {
                chunks.Add(current.ToString());
                current.Clear();
                currentBytes = 0;
            }

            if (currentBytes > 0)
            {
                current.Append(' ');
                currentBytes++;
            }
            current.Append(unit);
            currentBytes += unitBytes;
        }

        if (currentBytes > 0)
            chunks.Add(current.ToString());

        return chunks;
    }

    private static IEnumerable<string> SplitSentences(string line)
    {
        int start = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (Array.IndexOf(SentenceEnders, line[i]) < 0)
                continue;

            int end = i + 1;
            while (end < line.Length && ClosingChars.Contains(line[end]))
                end++;

            // "3.5" or "a.b" must not split; a boundary needs whitespace (or end of line) after it.
            if (end < line.Length && !char.IsWhiteSpace(line[end]))
                continue;

            string sentence = line[start..end].Trim();
            if (sentence.Length > 0)
                yield return sentence;
            start = end;
            i = end - 1;
        }

        string tail = line[start..].Trim();
        if (tail.Length > 0)
            yield return tail;
    }

    private static void AddUnits(string sentence, int maxBytes, List<string> output)
    {
        if (ByteCount(sentence) <= maxBytes)
        {
            output.Add(sentence);
            return;
        }

        foreach (var clause in SplitAfterAny(sentence, ClauseBreaks))
        {
            if (ByteCount(clause) <= maxBytes)
                output.Add(clause);
            else
                AddWordUnits(clause, maxBytes, output);
        }
    }

    private static void AddWordUnits(string clause, int maxBytes, List<string> output)
    {
        var current = new StringBuilder();
        int currentBytes = 0;

        foreach (var word in clause.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int wordBytes = ByteCount(word);

            if (wordBytes > maxBytes)
            {
                if (currentBytes > 0)
                {
                    output.Add(current.ToString());
                    current.Clear();
                    currentBytes = 0;
                }
                AddHardSplit(word, maxBytes, output);
                continue;
            }

            if (currentBytes > 0 && currentBytes + 1 + wordBytes > maxBytes)
            {
                output.Add(current.ToString());
                current.Clear();
                currentBytes = 0;
            }

            if (currentBytes > 0)
            {
                current.Append(' ');
                currentBytes++;
            }
            current.Append(word);
            currentBytes += wordBytes;
        }

        if (currentBytes > 0)
            output.Add(current.ToString());
    }

    // Last resort for a single "word" larger than the budget; splits on text-element boundaries so
    // Devanagari conjuncts and combining marks are never cut in half.
    private static void AddHardSplit(string word, int maxBytes, List<string> output)
    {
        var current = new StringBuilder();
        int currentBytes = 0;
        var elements = StringInfo.GetTextElementEnumerator(word);

        while (elements.MoveNext())
        {
            string element = (string)elements.Current;
            int elementBytes = ByteCount(element);
            if (currentBytes > 0 && currentBytes + elementBytes > maxBytes)
            {
                output.Add(current.ToString());
                current.Clear();
                currentBytes = 0;
            }
            current.Append(element);
            currentBytes += elementBytes;
        }

        if (currentBytes > 0)
            output.Add(current.ToString());
    }

    private static IEnumerable<string> SplitAfterAny(string text, char[] delimiters)
    {
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (Array.IndexOf(delimiters, text[i]) < 0)
                continue;

            string piece = text[start..(i + 1)].Trim();
            if (piece.Length > 0)
                yield return piece;
            start = i + 1;
        }

        string tail = text[start..].Trim();
        if (tail.Length > 0)
            yield return tail;
    }

    private static string CollapseWhitespace(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool lastWasSpace = true;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace)
                    sb.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static int ByteCount(string s) => Encoding.UTF8.GetByteCount(s);
}
