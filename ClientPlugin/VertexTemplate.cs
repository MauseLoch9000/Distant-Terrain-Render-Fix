using System;
using System.Text;
using System.Text.RegularExpressions;

namespace DistantTerrainRenderFix
{
    // Recognize the reviewed HLSL dialect, not arbitrary preprocessor input. Keep
    // directives opaque: spacing in an include name or macro can be significant.
    internal static class VertexTemplate
    {
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        const string ReviewedTokens = "35275d17b41c2bc8c07816cb3218eccdf29b7ac7f3eb2d5adfdbbdc2c29fe51a";
        const string Declaration = "float spherizeScale = clamp ( ( distance - 30000 ) / 50000.0f , 0 , 0.8f ) ;";
        static readonly Regex Token = new Regex(@"\G(?:[ \t\r\n]+|//[^\r\n]*|/\*(?:[^*]|\*(?!/))*\*/|\#[^\r\n]*|[a-zA-Z_][a-zA-Z_0-9]*|(?:[0-9]|\.[0-9])(?:[eEpP][+-]|[a-zA-Z_0-9.])*|>>=|<<=|\+\+|--|<<|>>|<=|>=|==|!=|&&|\|\||[+*/%&|^\-]=|::|[(){}\[\];,.!~?:+*/%&|^=<>\-])");

        internal static byte[] Edit(byte[] raw)
        {
            string s = Utf8.GetString(raw);
            // Phase-one continuations and control bytes can change token or directive boundaries.
            if (s.IndexOf('\\') >= 0 || s.IndexOf("??", StringComparison.Ordinal) >= 0 ||
                Array.Exists(s.ToCharArray(), c => c < ' ' && c != '\t' && c != '\r' && c != '\n'))
                throw new NotSupportedException("unsupported shader encoding or continuation");
            int start = s.Length > 0 && s[0] == '\ufeff' ? 1 : 0, end = start, insert = -1, matched = 0;
            string[] declaration = Declaration.Split(' ');
            var canonical = new StringBuilder();
            for (var m = Token.Match(s, start); m.Success; m = m.NextMatch())
            {
                end = m.Index + m.Length;
                string t = m.Value;
                if (t[0] == ' ' || t[0] == '\t' || t[0] == '\r' || t[0] == '\n' || t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("/*", StringComparison.Ordinal)) continue;
                if (t[0] == '#')
                {
                    for (int j = m.Index - 1; j >= start && s[j] != '\n' && s[j] != '\r'; j--)
                        if (s[j] != ' ' && s[j] != '\t') throw new NotSupportedException("misplaced shader directive");
                    // Normalize only whitespace separating the directive keyword from its
                    // operand. Never fold whitespace inside names, strings or macro bodies.
                    t = Regex.Replace(t.TrimEnd(' ', '\t'), @"^#[ \t]*([A-Za-z]+)[ \t]+", "#$1 ");
                    t = Regex.Replace(t, @"^#[ \t]+", "#");
                }
                canonical.Append(t).Append('\n');
                matched = t == declaration[matched] ? matched + 1 : t == declaration[0] ? 1 : 0;
                if (matched == declaration.Length)
                {
                    if (insert >= 0) throw new NotSupportedException("duplicate spherical blend");
                    insert = end;
                    matched = 0;
                }
            }
            // Preserve the enclosing conditions, producers, geometry and lighting consumers,
            // and all other executable tokens. A local spelling match alone proves none of these.
            if (end != s.Length || insert < 0 || Contract.Hash(Utf8.GetBytes(canonical.ToString())) != ReviewedTokens)
                throw new NotSupportedException("unknown vertex template contract");
            return Utf8.GetBytes(s.Insert(insert, "\n\t\tspherizeScale *= 0.00f;"));
        }
    }
}
