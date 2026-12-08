using System.IO;
using System.Text;

namespace IndicF5.Net;

/// <summary>
/// Tokenizer for Indic text used by the IndicF5/F5-TTS model.
/// The F5-TTS model uses a character-level vocabulary loaded from vocab.txt.
/// Each character (including Devanagari, spaces, punctuation) maps to an integer ID.
/// </summary>
public class TextTokenizer
{
    private readonly Dictionary<string, int> _charToId;
    private readonly Dictionary<int, string> _idToChar;
    private readonly int _spaceId;

    /// <summary>
    /// Load the tokenizer from a vocab.txt file.
    /// The vocab file has one token per line, with the line number (0-indexed) as the ID.
    /// </summary>
    public TextTokenizer(string vocabPath)
    {
        _charToId = new Dictionary<string, int>();
        _idToChar = new Dictionary<int, string>();

        if (!File.Exists(vocabPath))
        {
            throw new FileNotFoundException($"Vocabulary file not found: {vocabPath}");
        }

        string[] lines = File.ReadAllLines(vocabPath, Encoding.UTF8);
        for (int i = 0; i < lines.Length; i++)
        {
            // Keep whitespace tokens intact (index 0 is space ' ', plus NBSP/thin spaces).
            string token = lines[i];
            _charToId.TryAdd(token, i);
            _idToChar[i] = token;
        }

        _spaceId = _charToId.GetValueOrDefault(" ", 0);
    }

    /// <summary>
    /// Tokenize text to integer IDs using Unicode scalar (Rune) encoding.
    /// Normalizes punctuation and whitespace, then maps each scalar to its vocab ID.
    /// </summary>
    public int[] Tokenize(string text)
    {
        string cleaned = text
            .Replace(";", ",")
            .Replace("“", "\"")
            .Replace("”", "\"")
            .Replace("‘", "'")
            .Replace("’", "'")
            .Replace("—", ",")
            .Replace("–", "-")
            .Replace("…", "...")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ');

        var ids = new List<int>(cleaned.Length);
        bool previousWasSpace = false;

        foreach (Rune rune in cleaned.EnumerateRunes())
        {
            int id = _charToId.TryGetValue(rune.ToString(), out int mapped)
                ? mapped
                : _spaceId;

            if (id == _spaceId)
            {
                if (previousWasSpace)
                    continue;
                previousWasSpace = true;
            }
            else
            {
                previousWasSpace = false;
            }

            ids.Add(id);
        }

        return ids.ToArray();
    }

    /// <summary>
    /// Convert token IDs back to text.
    /// </summary>
    public string Detokenize(int[] ids)
    {
        var sb = new StringBuilder();
        foreach (int id in ids)
        {
            if (_idToChar.TryGetValue(id, out string? token))
            {
                sb.Append(token);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Get the vocabulary size.
    /// </summary>
    public int VocabSize => _idToChar.Count;
}
