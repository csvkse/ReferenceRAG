using System;
using System.Collections.Generic;
using System.Text;

namespace ReferenceRAG.Core.Features.Codebase;

public interface IIdentifierTokenizerStrategy
{
    void ExpandIdentifiers(string token, ICollection<string> output);
}

/// <summary>
/// Pure-ASCII CamelCase / PascalCase / snake_case / dot-path subword expander.
/// Strictly ignores CJK / non-ASCII tokens so Chinese natural language tokenization is unaffected.
/// </summary>
public sealed class CamelSnakeIdentifierTokenizerStrategy : IIdentifierTokenizerStrategy
{
    public static readonly CamelSnakeIdentifierTokenizerStrategy Default = new();

    private readonly int _minLength;
    private readonly int _maxLength;
    private readonly int _maxSubwords;

    public CamelSnakeIdentifierTokenizerStrategy(int minLength = 4, int maxLength = 64, int maxSubwords = 6)
    {
        _minLength = minLength;
        _maxLength = maxLength;
        _maxSubwords = maxSubwords;
    }

    public void ExpandIdentifiers(string token, ICollection<string> output)
    {
        if (string.IsNullOrEmpty(token) || token.Length < _minLength || token.Length > _maxLength)
            return;

        bool hasUpper = false;
        bool hasLower = false;
        bool hasSep = false;

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (c > 127) return; // Non-ASCII (e.g. CJK): do not touch
            if (c >= 'A' && c <= 'Z') hasUpper = true;
            else if (c >= 'a' && c <= 'z') hasLower = true;
            else if (c == '_' || c == '-' || c == '.') hasSep = true;
        }

        if (!hasSep && !(hasUpper && hasLower))
            return;

        int added = 0;
        var sb = new StringBuilder(32);

        void Flush()
        {
            if (sb.Length >= 2 && added < _maxSubwords)
            {
                var sub = sb.ToString().ToLowerInvariant();
                if (!string.Equals(sub, token, StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(sub);
                    added++;
                }
            }
            sb.Clear();
        }

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (c == '_' || c == '-' || c == '.')
            {
                Flush();
                continue;
            }

            if (sb.Length > 0 && c >= 'A' && c <= 'Z')
            {
                char prev = token[i - 1];
                bool prevLower = prev >= 'a' && prev <= 'z';
                bool nextLower = i + 1 < token.Length && token[i + 1] >= 'a' && token[i + 1] <= 'z';
                if (prevLower || (prev >= 'A' && prev <= 'Z' && nextLower))
                {
                    Flush();
                }
            }

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
        }

        Flush();
    }
}
