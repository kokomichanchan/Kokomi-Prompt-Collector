using System;
using System.Collections.Generic;
using System.Text;

namespace KokomiCollector
{
    public sealed class SearchTerm
    {
        public string Text { get; private set; }
        public bool Negated { get; private set; }
        public bool Exact { get; private set; }

        public SearchTerm(string text, bool negated, bool exact)
        {
            Text = text;
            Negated = negated;
            Exact = exact;
        }
    }

    public static class SearchTerms
    {
        private static bool IsSep(char c)
        {
            return c == ',' || c == '，' || c == '、' || c == '\r' || c == '\n';
        }

        private static bool IsQuote(char c)
        {
            return c == '"' || c == '“' || c == '”';
        }

        private static bool IsDelim(char c)
        {
            return c == ',' || c == '，' || c == '、' || c == '\r' || c == '\n'
                || c == '(' || c == ')' || c == '（' || c == '）'
                || c == '[' || c == ']' || c == '{' || c == '}'
                || c == ':' || c == '：' || c == '|' || c == '<' || c == '>' || c == '\u0001';
        }

        private static string Clean(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            bool inSpace = false;
            int start = 0;
            int end = raw.Length - 1;
            while (start <= end && char.IsWhiteSpace(raw[start])) start++;
            while (end >= start && char.IsWhiteSpace(raw[end])) end--;
            for (int i = start; i <= end; i++)
            {
                char c = raw[i];
                if (char.IsWhiteSpace(c))
                {
                    if (!inSpace)
                    {
                        sb.Append(' ');
                        inSpace = true;
                    }
                }
                else
                {
                    sb.Append(char.ToLowerInvariant(c));
                    inSpace = false;
                }
            }
            return sb.ToString();
        }

        public static List<SearchTerm> ParseTerms(string q)
        {
            var terms = new List<SearchTerm>();
            if (string.IsNullOrEmpty(q)) return terms;
            string s = q.ToLowerInvariant();
            int n = s.Length;
            int i = 0;
            while (i < n)
            {
                if (char.IsWhiteSpace(s[i]) || IsSep(s[i]))
                {
                    i++;
                    continue;
                }
                bool neg = s[i] == '-';
                if (neg)
                {
                    i++;
                    while (i < n && char.IsWhiteSpace(s[i])) i++;
                    if (i >= n || IsSep(s[i])) continue;
                }
                if (IsQuote(s[i]))
                {
                    int j = i + 1;
                    while (j < n && !IsQuote(s[j])) j++;
                    if (j < n)
                    {
                        string t = Clean(s.Substring(i + 1, j - i - 1));
                        if (t.Length > 0) terms.Add(new SearchTerm(t, neg, true));
                        i = j + 1;
                        continue;
                    }
                    i++;
                }
                int k = i;
                while (k < n && !IsSep(s[k]) && !IsQuote(s[k]))
                {
                    if (char.IsWhiteSpace(s[k]))
                    {
                        int m = k + 1;
                        while (m < n && char.IsWhiteSpace(s[m])) m++;
                        if (m < n && s[m] == '-') break;
                    }
                    k++;
                }
                string term = Clean(s.Substring(i, k - i));
                if (term.Length > 0) terms.Add(new SearchTerm(term, neg, false));
                i = k;
            }
            return terms;
        }

        public static string NormLoose(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '_') sb.Append(' ');
                else if (c == '，') sb.Append(',');
                else sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        private static bool IsBoundary(string text, int idx, int step)
        {
            int n = text.Length;
            while (idx >= 0 && idx < n && char.IsWhiteSpace(text[idx])) idx += step;
            if (idx < 0 || idx >= n) return true;
            return IsDelim(text[idx]);
        }

        public static bool TermInTextNormPattern(string text, string ndl, bool exact)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(ndl)) return false;
            string hay = NormLoose(text);
            int pos = 0;
            while (true)
            {
                int idx = hay.IndexOf(ndl, pos, StringComparison.Ordinal);
                if (idx < 0) return false;
                if (!exact) return true;
                if (IsBoundary(hay, idx - 1, -1) && IsBoundary(hay, idx + ndl.Length, 1))
                    return true;
                pos = idx + 1;
            }
        }

        public static bool TermInText(string text, string pattern, bool exact)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(pattern)) return false;
            return TermInTextNormPattern(text, NormLoose(pattern), exact);
        }

        public static int MatchRow(string text, string title, string summary, string tags, string sender, string note, string pattern, bool exact)
        {
            if (string.IsNullOrEmpty(pattern)) return 0;
            if (!string.IsNullOrEmpty(text) && TermInText(text, pattern, exact)) return 1;
            if (!string.IsNullOrEmpty(title) && TermInText(title, pattern, exact)) return 1;
            if (!string.IsNullOrEmpty(summary) && TermInText(summary, pattern, exact)) return 1;
            if (!string.IsNullOrEmpty(tags) && TermInText(tags, pattern, exact)) return 1;
            if (!string.IsNullOrEmpty(sender) && TermInText(sender, pattern, exact)) return 1;
            if (!string.IsNullOrEmpty(note) && TermInText(note, pattern, exact)) return 1;
            return 0;
        }
    }
}
