using System.Text;

namespace SaveVault.Core.Stores;

/// <summary>Parser mínimo do formato KeyValues (VDF/ACF) da Steam.</summary>
public static class Vdf
{
    public sealed class Node
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Node> Children { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? this[string key] => Values.GetValueOrDefault(key);
        public Node? Child(string key) => Children.GetValueOrDefault(key);
    }

    public static Node Parse(string text)
    {
        var tokens = Tokenize(text).GetEnumerator();
        var root = new Node();
        ParseInto(root, tokens, topLevel: true);
        return root;
    }

    private static void ParseInto(Node node, IEnumerator<string> tokens, bool topLevel)
    {
        while (tokens.MoveNext())
        {
            var key = tokens.Current;
            if (key == "}")
            {
                if (topLevel) continue;
                return;
            }
            if (!tokens.MoveNext())
                return;
            var value = tokens.Current;
            if (value == "{")
            {
                var child = new Node();
                ParseInto(child, tokens, topLevel: false);
                node.Children[key] = child;
            }
            else
            {
                node.Values[key] = value;
            }
        }
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c is '{' or '}') { i++; yield return c.ToString(); continue; }
            if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                        sb.Append(text[i] switch { 'n' => '\n', 't' => '\t', _ => text[i] });
                    }
                    else sb.Append(text[i]);
                    i++;
                }
                i++;
                yield return sb.ToString();
                continue;
            }
            // Token sem aspas
            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('{' or '}' or '"')) i++;
            yield return text[start..i];
        }
    }
}
