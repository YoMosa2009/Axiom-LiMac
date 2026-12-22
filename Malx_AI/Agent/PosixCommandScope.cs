using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    /// <summary>
    /// The bash, sh and zsh half of CommandSafetyReviewer: does a command touch anything outside the project
    /// folder, and is it risky. A security boundary, so whatever it cannot follow with certainty is refused.
    /// It reads command text only: what a program or script inside the project does when run is not visible here.
    /// Paths are always POSIX paths, whatever system this code runs on, so it is testable anywhere.
    /// </summary>
    internal static partial class PosixCommandScope
    {
        public static bool ReferencesPathOutsideScope(
            string command,
            string scopeRoot,
            string homeDirectory,
            out string? offending,
            Func<string, string?> resolveLink,
            Func<string, bool>? readableOutside = null,
            Func<string, string?>? environment = null,
            bool ignoreCase = false,
            Func<string, IEnumerable<string>?>? listDirectory = null,
            string? workingDirectory = null)
        {
            offending = null;
            if (string.IsNullOrWhiteSpace(command) || string.IsNullOrWhiteSpace(scopeRoot))
                return false;
            var walker = new Walker(scopeRoot, homeDirectory, resolveLink, readableOutside, environment, ignoreCase, listDirectory ?? DefaultListDirectory);
            if (!string.IsNullOrWhiteSpace(workingDirectory))
                walker.StartIn(workingDirectory);
            walker.Run(command);
            offending = walker.Offending;
            return offending != null;
        }

        /// <summary>True when Auto-Review should decline the command; the reason completes "because it ...".</summary>
        public static bool IsRisky(string command, bool isUnscoped, out string? reason, string? scopeRoot = null) =>
            (reason = RiskReason(command, isUnscoped, scopeRoot)) != null;

        public static string? RiskReason(string command, bool isUnscoped, string? scopeRoot = null)
        {
            if (string.IsNullOrWhiteSpace(command))
                return null;
            // Only the shape of the command matters here, so everything counts as inside.
            var walker = new Walker("/", "/", _ => null, null, null, false, _ => null);
            walker.Run(command);
            return Judge(command, walker, isUnscoped, scopeRoot);
        }

        /// <summary>The link's target when the path is a link (even a dangling one), the path itself when it exists, else null.</summary>
        public static string? DefaultResolveLink(string path)
        {
            var file = new FileInfo(path);
            if (file.LinkTarget is { } target)
                return target;
            return file.Exists || Directory.Exists(path) ? path : null;
        }

        public static IEnumerable<string>? DefaultListDirectory(string path) =>
            Directory.Exists(path) ? Directory.EnumerateFileSystemEntries(path).Select(entry => Path.GetFileName(entry)!) : null;

        // ------------------------------------------------------------------ syntax

        private sealed class Unreadable(string what) : Exception(what);

        private enum PartKind { Text, Variable, CommandOutput, Number, ProcessPipe }

        private sealed record Part(PartKind Kind, bool Quoted, string Text = "", string Operator = "", Word? Argument = null, List<Item>? Commands = null);

        private sealed class Word
        {
            public List<Part> Parts { get; } = [];
            public string Source = "";
            /// <summary>The word as typed when it is plain unquoted text, else null. Reserved words are only reserved like this.</summary>
            public string? Bare => Parts.Count == 1 && Parts[0].Kind == PartKind.Text && !Parts[0].Quoted ? Parts[0].Text : null;
        }

        private sealed class Item
        {
            public string? Operator;            // ; & && || | ( ) newline
            public Word? Word;                  // an argument, or the target of a redirection
            public string? Redirect;            // < > >> <> << <<< >& <&
            public Word? Body;                  // here-document text
        }

        private const int MaxLength = 32768, MaxDepth = 10, MaxAlternatives = 128, MaxEntries = 20000;

        private sealed class Lexer(string text, int depth)
        {
            private int _at;
            private readonly List<(Item Item, string End, bool Quoted, bool StripTabs)> _pending = [];

            private char Peek(int ahead = 0) => _at + ahead < text.Length ? text[_at + ahead] : '\0';

            private bool Take(string what)
            {
                if (_at + what.Length > text.Length || string.CompareOrdinal(text, _at, what, 0, what.Length) != 0)
                    return false;
                _at += what.Length;
                return true;
            }

            public List<Item> ReadList(bool untilParenthesis)
            {
                if (depth > MaxDepth)
                    throw new Unreadable("commands nested too deeply");
                var items = new List<Item>();
                int open = 0;
                bool commandStart = true, inTest = false;
                while (true)
                {
                    while (Peek() is ' ' or '\t' || (Peek() == '\\' && Peek(1) == '\n'))
                        _at += Peek() == '\\' ? 2 : 1;
                    if (_at >= text.Length)
                        break;
                    char c = Peek();
                    if (c == '#')
                    {
                        while (_at < text.Length && Peek() != '\n')
                            _at++;
                        continue;
                    }
                    if (c == '\n')
                    {
                        _at++;
                        if (inTest)
                            throw new Unreadable("a line break inside [[ ]]");
                        ReadHereDocuments();
                        items.Add(new Item { Operator = "\n" });
                        commandStart = true;
                        continue;
                    }

                    if ((c is '<' or '>') && Peek(1) == '(')
                    {
                        items.Add(new Item { Word = ReadWord() });
                        commandStart = false;
                        continue;
                    }

                    if (inTest)
                    {
                        // sh has no [[ ]]: there these operators would start another command.
                        if (c == '|' || c == ';' || (c == '&' && Peek(1) != '&'))
                            throw new Unreadable("an operator inside [[ ]]");
                        if (Take("&&") || Take("(") || Take(")"))
                            continue;
                    }

                    if (Take("(("))
                    {
                        if (!commandStart)
                            throw new Unreadable("'((' in the middle of a command");
                        var sum = new Word { Source = "((" };
                        sum.Parts.Add(Arithmetic(command: true, quoted: true));
                        items.Add(new Item { Word = Literal("((") });
                        items.Add(new Item { Word = sum });
                        commandStart = false;
                        continue;
                    }
                    if (c == '(')
                    {
                        // Anywhere else this is a function, an array or a zsh pattern that can run code.
                        if (!commandStart)
                            throw new Unreadable("'(' used for a function, array or pattern");
                        _at++;
                        open++;
                        items.Add(new Item { Operator = "(" });
                        continue;
                    }
                    if (c == ')')
                    {
                        _at++;
                        if (open == 0)
                        {
                            if (!untilParenthesis)
                                throw new Unreadable("an unmatched ')'");
                            if (_pending.Count > 0)
                                throw new Unreadable("an unfinished here-document");
                            return items;
                        }
                        open--;
                        items.Add(new Item { Operator = ")" });
                        commandStart = false;
                        continue;
                    }

                    if (Take(";;") || Take(";&"))
                        throw new Unreadable("a case statement");
                    string? op = Take("&&") ? "&&" : Take("||") ? "||" : Take("|&") ? "|" : Take("|") ? "|" : Take(";") ? ";"
                        : Peek() == '&' && Peek(1) != '>' && Take("&") ? "&" : null;
                    if (op != null)
                    {
                        items.Add(new Item { Operator = op });
                        commandStart = true;
                        continue;
                    }

                    // A file descriptor number directly before a redirection belongs to it.
                    int digits = _at;
                    while (digits < text.Length && char.IsAsciiDigit(text[digits]))
                        digits++;
                    if (digits > _at && digits < text.Length && text[digits] is '<' or '>')
                        _at = digits;
                    string? redirect = Take("<<<") ? "<<<" : Take("<<-") ? "<<-" : Take("<<") ? "<<" : Take("<>") ? "<>" : Take("<&") ? "<&" : Take("<") ? "<"
                        : Take("&>>") || Take("&>") ? ">" : Take(">>") || Take(">|") ? ">>" : Take(">&") ? ">&" : Take(">") ? ">" : null;
                    if (redirect != null)
                    {
                        // zsh reads ">!" as one operator, so what follows is the file, not an argument.
                        if (Peek() == '!')
                            throw new Unreadable("a redirection followed by '!'");
                        while (Peek() is ' ' or '\t')
                            _at++;
                        if (_at >= text.Length || Peek() is '\n' or ';' or '&' or '|' or ')' || (Peek() is '<' or '>' && Peek(1) != '('))
                            throw new Unreadable("a redirection with no target");
                        var item = new Item { Redirect = redirect, Word = ReadWord() };
                        if (redirect is "<<" or "<<-")
                        {
                            string source = item.Word.Source;
                            bool quoted = source.IndexOfAny(['\'', '"', '\\']) >= 0;
                            string end = string.Concat(item.Word.Parts.Select(p => p.Kind == PartKind.Text ? p.Text : throw new Unreadable("a here-document marker with an expansion")));
                            _pending.Add((item, end, quoted, redirect == "<<-"));
                            item.Redirect = "<<";
                        }
                        items.Add(item);
                        continue;
                    }

                    var word = ReadWord();
                    if (word.Bare == "[[" && commandStart)
                        inTest = true;
                    else if (word.Bare == "]]")
                        inTest = false;
                    commandStart = word.Bare is "if" or "then" or "else" or "elif" or "while" or "until" or "do" or "{" or "!" or "time";
                    items.Add(new Item { Word = word });
                }

                if (open > 0 || untilParenthesis || inTest)
                    throw new Unreadable("an unclosed bracket");
                if (_pending.Count > 0)
                    throw new Unreadable("an unfinished here-document");
                return items;
            }

            private static Word Literal(string value)
            {
                var word = new Word { Source = value };
                word.Parts.Add(new Part(PartKind.Text, false, value));
                return word;
            }

            private void ReadHereDocuments()
            {
                foreach (var (item, end, quoted, stripTabs) in _pending)
                {
                    var body = new StringBuilder();
                    bool closed = false;
                    while (_at < text.Length)
                    {
                        int next = text.IndexOf('\n', _at);
                        string line = next < 0 ? text[_at..] : text[_at..next];
                        _at = next < 0 ? text.Length : next + 1;
                        if (stripTabs)
                            line = line.TrimStart('\t');
                        if (line == end)
                        {
                            closed = true;
                            break;
                        }
                        // A joined line could hide or fake the end marker.
                        if (!quoted && line.EndsWith('\\'))
                            throw new Unreadable("a line continuation inside a here-document");
                        body.Append(line).Append('\n');
                    }
                    if (!closed)
                        throw new Unreadable("an unfinished here-document");
                    item.Body = quoted ? Literal(body.ToString()) : new Lexer(body.ToString(), depth + 1).ReadExpandingText();
                }
                _pending.Clear();
            }

            /// <summary>Text where only $, ` and \ are special: an unquoted here-document.</summary>
            private Word ReadExpandingText()
            {
                var word = new Word { Source = text };
                var buffer = new StringBuilder();
                ReadDoubleQuoted(word, buffer, '\0');
                Flush(word, buffer, true);
                return word;
            }

            private static void Flush(Word word, StringBuilder buffer, bool quoted)
            {
                if (buffer.Length == 0)
                    return;
                word.Parts.Add(new Part(PartKind.Text, quoted, buffer.ToString()));
                buffer.Clear();
            }

            private Word ReadWord(bool insideBraces = false, bool inQuotes = false)
            {
                int start = _at;
                var word = new Word();
                var buffer = new StringBuilder();
                while (_at < text.Length)
                {
                    char c = Peek();
                    if (insideBraces ? c == '}' : c is ' ' or '\t' or '\n' or ';' or '&' or '|' or ')')
                        break;
                    if (c is '<' or '>')
                    {
                        if (Peek(1) != '(' || buffer.Length > 0 || word.Parts.Count > 0)
                            break;
                        _at += 2;
                        word.Parts.Add(new Part(PartKind.ProcessPipe, false, Commands: Nested()));
                        continue;
                    }
                    if (c == '(' && !insideBraces)
                        throw new Unreadable("'(' used for a function, array or pattern");
                    if (c == '\\')
                    {
                        _at++;
                        if (_at >= text.Length)
                            throw new Unreadable("a trailing backslash");
                        if (Peek() != '\n')
                        {
                            Flush(word, buffer, false);
                            word.Parts.Add(new Part(PartKind.Text, true, Peek().ToString()));
                        }
                        _at++;
                        continue;
                    }
                    // Inside "${x:-...}" a single quote is an ordinary character, so it cannot be paired off.
                    if (inQuotes && (c == '\'' || (c == '$' && Peek(1) == '\'')))
                        throw new Unreadable("a single quote inside a quoted ${ }");
                    if (c == '\'')
                    {
                        int close = text.IndexOf('\'', _at + 1);
                        if (close < 0)
                            throw new Unreadable("an unclosed quote");
                        Flush(word, buffer, false);
                        word.Parts.Add(new Part(PartKind.Text, true, text[(_at + 1)..close]));
                        _at = close + 1;
                        continue;
                    }
                    if (c == '"' || (c == '$' && Peek(1) == '"'))
                    {
                        _at += c == '$' ? 2 : 1;
                        Flush(word, buffer, false);
                        int before = word.Parts.Count;
                        var quoted = new StringBuilder();
                        ReadDoubleQuoted(word, quoted, '"');
                        Flush(word, quoted, true);
                        if (word.Parts.Count == before)
                            word.Parts.Add(new Part(PartKind.Text, true));
                        continue;
                    }
                    if (c == '$' && Peek(1) == '\'')
                    {
                        _at += 2;
                        Flush(word, buffer, false);
                        word.Parts.Add(new Part(PartKind.Text, true, ReadAnsiQuoted()));
                        continue;
                    }
                    if (c == '$')
                    {
                        Flush(word, buffer, false);
                        ReadDollar(word, buffer, false);
                        continue;
                    }
                    if (c == '`')
                    {
                        Flush(word, buffer, false);
                        word.Parts.Add(new Part(PartKind.CommandOutput, false, Commands: ReadBackticks()));
                        continue;
                    }
                    buffer.Append(c);
                    _at++;
                }
                Flush(word, buffer, false);
                word.Source = text[start.._at];
                return word;
            }

            private void ReadDoubleQuoted(Word word, StringBuilder buffer, char close)
            {
                while (_at < text.Length)
                {
                    char c = Peek();
                    if (c == close && close != '\0')
                    {
                        _at++;
                        return;
                    }
                    if (c == '\\' && (Peek(1) is '$' or '`' or '\\' or '\n' || (Peek(1) == '"' && close == '"')))
                    {
                        if (Peek(1) != '\n')
                            buffer.Append(Peek(1));
                        _at += 2;
                        continue;
                    }
                    if (c == '$')
                    {
                        Flush(word, buffer, true);
                        ReadDollar(word, buffer, true);
                        continue;
                    }
                    if (c == '`')
                    {
                        Flush(word, buffer, true);
                        word.Parts.Add(new Part(PartKind.CommandOutput, true, Commands: ReadBackticks(close == '"')));
                        continue;
                    }
                    buffer.Append(c);
                    _at++;
                }
                if (close != '\0')
                    throw new Unreadable("an unclosed quote");
            }

            private string ReadAnsiQuoted()
            {
                var result = new StringBuilder();
                while (_at < text.Length)
                {
                    char c = text[_at++];
                    if (c == '\'')
                        return result.ToString();
                    if (c != '\\')
                    {
                        result.Append(c);
                        continue;
                    }
                    if (_at >= text.Length)
                        break;
                    char e = text[_at++];
                    int digits = e == 'x' ? 2 : e == 'u' ? 4 : e == 'U' ? 8 : 0, value;
                    if (digits > 0)
                    {
                        int from = _at;
                        while (_at < text.Length && _at - from < digits && char.IsAsciiHexDigit(text[_at]))
                            _at++;
                        value = from == _at ? -1 : Convert.ToInt32(text[from.._at], 16);
                    }
                    else if (e is >= '0' and <= '7')
                    {
                        int from = _at - 1;
                        while (_at < text.Length && _at - from < 3 && text[_at] is >= '0' and <= '7')
                            _at++;
                        value = Convert.ToInt32(text[from.._at], 8);
                    }
                    else
                    {
                        // \' would end the string in sh, which has no $'..', and shift every word after it.
                        value = e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '\\' => '\\', '"' => '"', _ => -1 };
                    }
                    if (value <= 0 || value > 0x10FFFF || value is >= 0xD800 and <= 0xDFFF)
                        throw new Unreadable("an escape inside $'..' that cannot be decoded");
                    result.Append(char.ConvertFromUtf32(value));
                }
                throw new Unreadable("an unclosed quote");
            }

            private List<Item> Nested()
            {
                if (_pending.Count > 0)
                    throw new Unreadable("a command substitution on a here-document line");
                var inner = new Lexer(text, depth + 1) { _at = _at };
                List<Item> items = inner.ReadList(untilParenthesis: true);
                _at = inner._at;
                return items;
            }

            private List<Item> ReadBackticks(bool inQuotes = false)
            {
                _at++;
                var inner = new StringBuilder();
                while (_at < text.Length)
                {
                    char c = text[_at++];
                    if (c == '`')
                        return new Lexer(inner.ToString(), depth + 1).ReadList(false);
                    if (c == '\\' && (Peek() is '`' or '\\' or '$' || (inQuotes && Peek() == '"')))
                        c = text[_at++];
                    inner.Append(c);
                }
                throw new Unreadable("an unclosed backquote");
            }

            /// <summary>Reads up to the closing "))". The part keeps the names the expression mentions, and "=" when it assigns.</summary>
            private Part Arithmetic(bool command, bool quoted)
            {
                int start = _at, open = 0;
                for (; _at < text.Length; _at++)
                {
                    if (text[_at] == '(')
                        open++;
                    else if (text[_at] == ')' && open-- == 0)
                        break;
                }
                if (Peek(1) != ')')
                    throw new Unreadable("an arithmetic expression that is really a command");
                string body = text[start.._at];
                _at += 2;
                // Anything but plain sums may be run as commands, by bash (which falls back) or by sh (which has no (( ))).
                if (!Regex.IsMatch(body, @"\A[\sA-Za-z0-9_$+\-*/%()=!<>&|^~?:,#{}]*\z")
                    || body.Contains("$(", StringComparison.Ordinal)
                    || Regex.IsMatch(body, @"[A-Za-z0-9_}]\s+[A-Za-z0-9_$]")
                    || (command && (body.Contains('/') || body.Contains('\n'))))
                    throw new Unreadable("an arithmetic expression that cannot be checked");
                bool assigns = Regex.IsMatch(body, @"(?<![=!<>])=(?!=)|<<=|>>=|\+\+|--");
                return new Part(PartKind.Number, quoted,
                    string.Join(' ', Regex.Matches(body, @"(?<![0-9#])[A-Za-z_][A-Za-z0-9_]*").Select(m => m.Value)), assigns ? "=" : "");
            }

            private void ReadDollar(Word word, StringBuilder buffer, bool quoted)
            {
                _at++;
                if (Take("(("))
                {
                    word.Parts.Add(Arithmetic(command: false, quoted));
                    return;
                }
                if (Take("("))
                {
                    word.Parts.Add(new Part(PartKind.CommandOutput, quoted, Commands: Nested()));
                    return;
                }
                if (Peek() == '[')
                    throw new Unreadable("old-style $[ ] arithmetic");
                if (Take("{"))
                {
                    bool length = Peek() == '#' && Peek(1) != '}' && Take("#");
                    bool indirect = Peek() == '!' && Peek(1) != '}' && Take("!");
                    string name = ReadName();
                    if (name.Length == 0)
                        throw new Unreadable("a ${ } form that cannot be checked");
                    string op = "";
                    foreach (string candidate in new[] { ":-", ":=", ":+", ":?", "##", "%%", "//", "-", "=", "+", "?", "#", "%", "/", ":", "^^", "^", ",,", ",", "@" })
                    {
                        if (Take(candidate))
                        {
                            op = candidate;
                            break;
                        }
                    }
                    Word? argument = null;
                    if (Peek() != '}')
                    {
                        if (op.Length == 0)
                            throw new Unreadable("a ${ } form that cannot be checked");
                        argument = ReadWord(insideBraces: true, inQuotes: quoted);
                    }
                    if (!Take("}"))
                        throw new Unreadable("an unclosed ${");
                    if (length)
                        word.Parts.Add(new Part(PartKind.Number, quoted));
                    else
                        word.Parts.Add(new Part(PartKind.Variable, quoted, name, indirect ? "!" : op, argument));
                    return;
                }

                // zsh's $=x, $~x, $^x and $+x all expand x.
                if (Peek() is '=' or '~' or '^' or '+' && (char.IsAsciiLetterOrDigit(Peek(1)) || Peek(1) is '_' or '{'))
                    throw new Unreadable("a zsh-style expansion flag after '$'");
                string plain = Peek() is '?' or '#' or '$' or '!' or '@' or '*' or '-' || char.IsAsciiDigit(Peek()) ? text[_at++].ToString() : ReadName();
                if (plain.Length == 0)
                {
                    buffer.Append('$');
                    return;
                }
                // zsh reads $PWD:h and $x[1] as operations on the value.
                if (Peek() == '[' || (Peek() == ':' && (char.IsAsciiLetter(Peek(1)) || Peek(1) == '&')))
                    throw new Unreadable($"a zsh-style modifier after ${plain}");
                word.Parts.Add(new Part(PartKind.Variable, quoted, plain));
            }

            private string ReadName()
            {
                int from = _at;
                if (_at < text.Length && (char.IsAsciiLetter(Peek()) || Peek() == '_'))
                {
                    while (_at < text.Length && (char.IsAsciiLetterOrDigit(Peek()) || Peek() == '_'))
                        _at++;
                }
                else if (_at < text.Length && (char.IsAsciiDigit(Peek()) || Peek() is '?' or '#' or '$' or '!' or '@' or '*'))
                {
                    _at++;
                }
                return text[from.._at];
            }
        }

        // ------------------------------------------------------------------ expansion and checking

        /// <summary>
        /// One thing a word may turn into. Pattern is the text with quoted pattern characters escaped by a
        /// backslash, so that brace and wildcard expansion only see the unquoted ones.
        /// </summary>
        private sealed record Value(IReadOnlyList<string> Patterns, bool Opaque, bool Quoted, string Source)
        {
            public IEnumerable<string> Texts => Patterns.Select(Unescape);
        }

        private static string Escape(string literal) => Regex.Replace(literal, @"[\\*?\[\]{},]", @"\$0");
        private static string Unescape(string pattern) => Regex.Replace(pattern, @"\\(.)", "$1", RegexOptions.Singleline);

        private static bool HasWildcard(string pattern)
        {
            for (int i = 0; i < pattern.Length; i++)
            {
                if (pattern[i] == '\\')
                    i++;
                else if (pattern[i] is '*' or '?' || (pattern[i] == '[' && pattern.IndexOf(']', i + 1) > i + 1))
                    return true;
            }
            return false;
        }

        private sealed record Invocation(string Name, List<string> Arguments);

        private sealed class State
        {
            public HashSet<string> Folders = new(StringComparer.Ordinal);
            public HashSet<string> Previous = new(StringComparer.Ordinal);
            /// <summary>A variable's possible values as patterns; null when it cannot be known.</summary>
            public Dictionary<string, List<string>?> Variables = new(StringComparer.Ordinal);

            public State Copy() => new()
            {
                Folders = new(Folders, StringComparer.Ordinal),
                Previous = new(Previous, StringComparer.Ordinal),
                Variables = new(Variables, StringComparer.Ordinal)
            };
        }

        private sealed partial class Walker
        {
            private readonly string _root, _rootReal, _home;
            private readonly Func<string, string?> _resolve;
            private readonly Func<string, bool>? _readable;
            private readonly Func<string, string?>? _environment;
            private readonly Func<string, IEnumerable<string>?> _list;
            private readonly StringComparison _comparison;
            private State _state = new();
            private int _loops, _conditions, _depth, _work;
            private bool _linked;
            /// <summary>The words of this declaration were already assigned one by one.</summary>
            private bool _declared;

            public string? Offending;
            public readonly List<Invocation> Invocations = [];
            public bool Unparsed, Dynamic;

            public Walker(string root, string home, Func<string, string?> resolve, Func<string, bool>? readable,
                Func<string, string?>? environment, bool ignoreCase, Func<string, IEnumerable<string>?> list)
            {
                _resolve = resolve;
                _readable = readable;
                _environment = environment;
                _list = list;
                _comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                _home = home ?? "";
                _root = root.StartsWith('/') ? Normalize(root) : "";
                try { _rootReal = _root.Length == 0 ? "" : Real(_root, 0); }
                catch { _rootReal = ""; }
                _state.Folders.Add(_root);
            }

            private void Refuse(string what) => Offending ??= what.Length > 300 ? what[..300] : what;

            /// <summary>The folder the shell starts in, absolute or relative to the project, which it must be inside.</summary>
            public void StartIn(string folder)
            {
                if (_rootReal.Length == 0)
                    return;
                try
                {
                    string full = Normalize(folder.StartsWith('/') ? folder : _root + "/" + folder);
                    if (!Inside(full))
                    {
                        Refuse(folder);
                        return;
                    }
                    _state.Folders = new(StringComparer.Ordinal) { full, Real(full, 0) };
                }
                catch
                {
                    Refuse(folder);
                }
            }

            public void Run(string command)
            {
                if (_rootReal.Length == 0)
                {
                    Refuse("a project folder that cannot be resolved");
                    return;
                }
                try
                {
                    if (command.Length > MaxLength)
                        throw new Unreadable("a command too long to check");
                    if (command.Any(c => char.IsControl(c) && c is not ('\t' or '\n')))
                        throw new Unreadable("a control character in the command");
                    Walk(new Lexer(command, 0).ReadList(false));
                }
                catch (Unreadable ex)
                {
                    Unparsed = true;
                    Refuse(ex.Message);
                }
                catch (Exception ex)
                {
                    // A path that cannot be examined, or anything unforeseen, must never pass.
                    Unparsed = true;
                    Refuse("a command that could not be checked (" + ex.GetType().Name + ")");
                }
            }

            private void Spend(int amount = 1)
            {
                if ((_work += amount) > 200_000)
                    throw new Unreadable("a command too large to check");
            }

            // ---- paths

            private static string Normalize(string path)
            {
                var parts = new List<string>();
                foreach (string part in path.Split('/'))
                {
                    if (part is "" or ".")
                        continue;
                    if (part != "..")
                        parts.Add(part);
                    else if (parts.Count > 0)
                        parts.RemoveAt(parts.Count - 1);
                }
                return "/" + string.Join('/', parts);
            }

            /// <summary>Follows links component by component, so "link/.." means what the system makes of it.</summary>
            private string Real(string path, int hops)
            {
                string current = "";
                foreach (string part in path.Split('/'))
                {
                    if (part is "" or ".")
                        continue;
                    if (part == "..")
                    {
                        current = current.Length == 0 ? "" : current[..current.LastIndexOf('/')];
                        continue;
                    }
                    Spend();
                    string next = current + "/" + part;
                    string? target = _resolve(next);
                    if (target == null || string.Equals(target, next, StringComparison.Ordinal))
                    {
                        current = next;
                        continue;
                    }
                    if (hops > 30)
                        throw new Unreadable("links that loop");
                    current = Real(target.StartsWith('/') ? target : current + "/" + target, hops + 1).TrimEnd('/');
                }
                return current.Length == 0 ? "/" : current;
            }

            private bool Under(string path, string root) =>
                root == "/" || path.Equals(root, _comparison) || path.StartsWith(root + "/", _comparison);

            private bool Inside(string full)
            {
                string logical = Normalize(full);
                return (Under(logical, _root) || Under(logical, _rootReal)) && Under(Real(full, 0), _rootReal);
            }

            private static readonly string[] Devices = ["/dev/null", "/dev/stdout", "/dev/stderr", "/dev/stdin"];

            /// <summary>Checks one literal path (no expansion left) from every folder the shell may be in.</summary>
            private void CheckPath(string path, bool read = false, string? shown = null)
            {
                if (path.Length == 0 || Devices.Contains(path, StringComparer.Ordinal))
                    return;
                shown ??= path;
                if (path[0] == '~')
                {
                    int slash = path.IndexOf('/');
                    if (slash < 0 ? path != "~" : slash != 1)
                    {
                        Refuse(shown);
                        return;
                    }
                    path = _home + path[1..];
                    if (!path.StartsWith('/'))
                    {
                        Refuse(shown);
                        return;
                    }
                }
                if (_linked && path.Split('/').Contains(".."))
                {
                    Refuse(shown + " (follows a link made by the same command)");
                    return;
                }
                foreach (string folder in path[0] == '/' ? (IEnumerable<string>)[""] : _state.Folders)
                {
                    string full = path[0] == '/' ? path : folder.TrimEnd('/') + "/" + path;
                    if (Inside(full))
                        continue;
                    // An attached file: only when named exactly, and only where the command reads it.
                    if (read && path[0] == '/' && Readable(path))
                        continue;
                    Refuse(shown);
                    return;
                }
            }

            private bool Readable(string path)
            {
                if (_readable == null || !path.StartsWith('/'))
                    return false;
                string full = Normalize(path);
                // The caller's test may ignore case (AgentScope does): a folder differing only in case is not the project.
                if (!Under(full, _root) && full.StartsWith(_root + "/", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.Equals(full, path, StringComparison.Ordinal) || !_readable(full))
                    return false;
                string real = Real(full, 0);
                return string.Equals(real, full, StringComparison.Ordinal) || _readable(real);
            }

            private static Regex Wildcard(string pattern, bool ignoreCase)
            {
                var regex = new StringBuilder(@"\A");
                for (int i = 0; i < pattern.Length; i++)
                {
                    char c = pattern[i];
                    if (c == '\\' && i + 1 < pattern.Length)
                        regex.Append(Regex.Escape(pattern[++i].ToString()));
                    else if (c == '*')
                        regex.Append(".*");
                    else if (c == '?')
                        regex.Append('.');
                    else if (c == '[' && pattern.IndexOf(']', i + 2) is int end and > 0)
                    {
                        // Which characters a bracket takes differs between shells; taking any one is the safe side.
                        regex.Append('.');
                        i = end;
                    }
                    else
                        regex.Append(Regex.Escape(c.ToString()));
                }
                return new Regex(regex.Append(@"\z").ToString(),
                    RegexOptions.Singleline | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromSeconds(1));
            }

            /// <summary>Checks a word after brace expansion: the text itself and, for wildcards, everything it matches now.</summary>
            private void CheckPattern(string pattern, bool read, string shown)
            {
                string literal = Unescape(pattern);
                if (!HasWildcard(pattern))
                {
                    CheckPath(literal, read, shown);
                    return;
                }
                CheckPath(literal, false, shown);
                if (Offending != null)
                    return;

                if (literal.StartsWith('~'))
                    pattern = Escape(_home) + pattern[(pattern.IndexOf('~') + 1)..];
                bool absolute = pattern.StartsWith('/');
                List<string> found = absolute ? [""] : _state.Folders.Select(f => f.TrimEnd('/')).ToList();
                foreach (string part in pattern.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    var next = new List<string>();
                    if (!HasWildcard(part))
                    {
                        next.AddRange(found.Select(f => f + "/" + Unescape(part)));
                    }
                    else
                    {
                        // ".*" and friends match ".." in sh and older bash.
                        bool dotted = part.StartsWith('.') || part.StartsWith(@"\.", StringComparison.Ordinal);
                        Regex regex = Wildcard(part, _comparison == StringComparison.OrdinalIgnoreCase);
                        if (dotted && regex.IsMatch(".."))
                        {
                            Refuse(shown);
                            return;
                        }
                        // "**" reaches any depth (and "***" follows links): not followed here.
                        if (part.Length > 1 && part.All(c => c == '*'))
                        {
                            Refuse(shown);
                            return;
                        }
                        foreach (string folder in found)
                        {
                            foreach (string name in _list(folder.Length == 0 ? "/" : folder) ?? [])
                            {
                                Spend();
                                if ((dotted || !name.StartsWith('.')) && regex.IsMatch(name))
                                    next.Add(folder + "/" + name);
                            }
                        }
                    }
                    if (next.Count > MaxEntries)
                        throw new Unreadable("a wildcard matching too many files to check");
                    found = next;
                }
                foreach (string match in found)
                {
                    if (!Inside(match))
                    {
                        Refuse(shown);
                        return;
                    }
                }
            }

            private static readonly Regex UrlStart = new(@"\A(?!file:)[A-Za-z][A-Za-z0-9+.\-]+://", RegexOptions.IgnoreCase);

            /// <summary>
            /// An argument of a program whose options are not known: it may be a path as a whole, or carry one
            /// after an option letter, "=", "@", ":" or ",".
            /// </summary>
            private void CheckArgument(string pattern, bool read, string shown)
            {
                string text = Unescape(pattern);
                if (Regex.IsMatch(text, @"\$\(?\{?HOME\b|\$\{?OLDPWD\b"))
                {
                    Refuse(shown);
                    return;
                }
                if (text.Contains("file:", StringComparison.OrdinalIgnoreCase))
                {
                    int at = text.IndexOf("file:", StringComparison.OrdinalIgnoreCase);
                    string rest = text[(at + 5)..];
                    if (rest.StartsWith("//", StringComparison.Ordinal))
                        rest = rest[2..];
                    // Encoded, relative or host forms are read differently by different programs.
                    if (!rest.StartsWith('/') || rest.IndexOfAny(['%', '{', '[', '?', '#']) >= 0)
                        Refuse(shown);
                    else
                        CheckPath(rest, read, shown);
                    return;
                }

                if (UrlStart.IsMatch(text))
                {
                    if (text.Split('/').Contains(".."))
                        CheckPath(text, false, shown);
                    return;
                }

                bool option = text.StartsWith('-');
                if (!option)
                    CheckPattern(pattern, read, shown);
                else if (text.Split('/').Contains(".."))
                    CheckPath(text, false, shown);

                if (option && !text.StartsWith("--", StringComparison.Ordinal) && text.Length > 2)
                {
                    if (!text.Contains('='))
                        CheckEmbedded(pattern, 2, shown);
                    int letters = 1;
                    while (letters < text.Length && letters <= 4 && char.IsAsciiLetter(text[letters]))
                        letters++;
                    if (letters > 2 && letters < text.Length && (text[letters] is '/' or '~' || text[letters..].StartsWith("..", StringComparison.Ordinal)))
                        CheckEmbedded(pattern, letters, shown);
                }

                for (int i = 0; i < pattern.Length - 1; i++)
                {
                    if (pattern[i] == '\\' && pattern[i + 1] != ',')
                    {
                        i++;
                        continue;
                    }
                    if (pattern[i] is '=' or '@' or ':' or ',' or '<')
                        CheckEmbedded(pattern, i + 1, shown);
                }
            }

            private void CheckEmbedded(string pattern, int from, string shown)
            {
                // Never split an escape in two.
                if (from >= pattern.Length || Offending != null)
                    return;
                string rest = pattern[from..];
                string text = Unescape(rest);
                if (UrlStart.IsMatch(text))
                    return;
                if (text.Length > 0 && (text[0] is '/' or '~' || text.Split('/').Contains("..")))
                    CheckPattern(rest, false, text);
                else if (text.Contains('/'))
                    CheckPath(text, false, shown);
            }

            // ---- expansion

            private List<string>? Lookup(string name) => name switch
            {
                "HOME" when _home.Length > 0 => [Escape(_home)],
                "PWD" => _state.Folders.Select(Escape).ToList(),
                "OLDPWD" => _state.Previous.Count > 0 ? _state.Previous.Select(Escape).ToList() : null,
                "?" or "#" or "$" or "!" or "RANDOM" or "SECONDS" or "LINENO" or "UID" or "EUID" => ["0"],
                _ => _state.Variables.TryGetValue(name, out var values) ? values : null
            };

            private Value Expand(Word word)
            {
                List<string> results = [""];
                bool opaque = false, splits = false;
                bool quoted = word.Parts.All(p => p.Quoted || p.Kind == PartKind.Text);
                foreach (Part part in word.Parts)
                {
                    List<string>? options = null;
                    switch (part.Kind)
                    {
                        case PartKind.Text:
                            options = [part.Quoted ? Escape(part.Text) : part.Text];
                            break;
                        case PartKind.Number:
                            foreach (string name in part.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                            {
                                // bash evaluates a variable inside arithmetic, running whatever its value holds.
                                if (_state.Variables.TryGetValue(name, out var numbers) && (numbers == null || numbers.Any(v => !Regex.IsMatch(v, @"\A-?\d*\*?\z"))))
                                    Refuse($"arithmetic on ${name}, whose value is not a known number");
                            }
                            if (part.Operator == "=")
                                foreach (string name in part.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                                {
                                    if (FixedVariables.Contains(name) || name is "PATH" or "IFS")
                                        Refuse($"changing {name}");
                                    _state.Variables[name] = ["*"];
                                }
                            // Some number: as a path it could match any name.
                            options = ["*"];
                            break;
                        case PartKind.ProcessPipe:
                            Subshell(part.Commands!);
                            // Shells and source refuse to run anything under /dev.
                            options = ["/dev/stdin"];
                            break;
                        case PartKind.CommandOutput:
                            Subshell(part.Commands!);
                            options = KnownOutput(part.Commands!);
                            splits |= !part.Quoted;
                            break;
                        case PartKind.Variable:
                            options = ExpandVariable(part);
                            splits |= !part.Quoted;
                            break;
                    }
                    if (options == null)
                    {
                        opaque = true;
                        options = [""];
                    }
                    if ((long)results.Count * options.Count > MaxAlternatives)
                        throw new Unreadable("a word with too many possible values");
                    results = (from head in results from tail in options select head + tail).ToList();
                }

                if (splits)
                {
                    // bash splits an unquoted value into several words; zsh does not. Check both.
                    results.AddRange(results.SelectMany(r => r.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries)).ToList());
                }
                var braced = new List<string>();
                foreach (string result in results.Distinct(StringComparer.Ordinal))
                    Braces(result, braced, 0);
                return new Value(braced.Distinct(StringComparer.Ordinal).ToList(), opaque, quoted, word.Source);
            }

            private List<string>? ExpandVariable(Part part)
            {
                List<string>? known = Lookup(part.Text);
                Value? argument = part.Argument == null ? null : Expand(part.Argument);
                List<string>? other = argument is { Opaque: false } ? argument.Patterns.ToList() : argument == null ? [""] : null;
                switch (part.Operator)
                {
                    case "":
                        return known;
                    case ":-" or "-":
                        return known == null || other == null ? null : known.Concat(other).Distinct().ToList();
                    case ":=" or "=":
                        if (FixedVariables.Contains(part.Text) || part.Text is "PATH" or "IFS")
                            Refuse($"changing {part.Text}");
                        List<string>? both = known == null || other == null ? null : known.Concat(other).Distinct().ToList();
                        _state.Variables[part.Text] = both;
                        return both;
                    case ":+" or "+":
                        return other == null ? null : other.Append("").Distinct().ToList();
                    case ":?" or "?":
                        return known;
                    case ":" when part.Argument?.Source.StartsWith(":=", StringComparison.Ordinal) == true:
                        Refuse($"changing {part.Text}");
                        return null;
                    default:
                        return null;
                }
            }

            private List<string>? KnownOutput(List<Item> commands) =>
                commands is [{ Redirect: null, Word.Source: "pwd" }] ? _state.Folders.Select(Escape).ToList() : null;

            private void Braces(string pattern, List<string> into, int level)
            {
                Spend();
                if (into.Count > MaxAlternatives || level > 8)
                    throw new Unreadable("a brace expansion too large to check");
                for (int open = 0; open < pattern.Length; open++)
                {
                    if (pattern[open] == '\\')
                    {
                        open++;
                        continue;
                    }
                    if (pattern[open] != '{')
                        continue;
                    int depth = 0, close = -1;
                    var commas = new List<int>();
                    for (int i = open + 1; i < pattern.Length && close < 0; i++)
                    {
                        if (pattern[i] == '\\')
                            i++;
                        else if (pattern[i] == '{')
                            depth++;
                        else if (pattern[i] == '}')
                        {
                            if (depth-- == 0)
                                close = i;
                        }
                        else if (pattern[i] == ',' && depth == 0)
                            commas.Add(i);
                    }
                    if (close < 0)
                        continue;
                    var choices = new List<string>();
                    if (commas.Count > 0)
                    {
                        int from = open + 1;
                        foreach (int comma in commas.Append(close))
                        {
                            choices.Add(pattern[from..comma]);
                            from = comma + 1;
                        }
                    }
                    else if (Regex.Match(pattern[(open + 1)..close], @"\A(?:(-?\d{1,6})\.\.(-?\d{1,6})|([A-Za-z])\.\.([A-Za-z]))(\.\.-?\d+)?\z") is { Success: true } range)
                    {
                        // A sequence only ever yields numbers or letters and the signs between them.
                        if (range.Groups[3].Success && (char.IsUpper(range.Groups[3].Value[0]) != char.IsUpper(range.Groups[4].Value[0])))
                            throw new Unreadable("a brace range over punctuation");
                        choices.Add("*");
                    }
                    else
                    {
                        continue;
                    }
                    // sh has no brace expansion, so the text as typed counts too.
                    if (level == 0)
                        into.Add(Regex.Replace(pattern, @"(?<!\\)[{}]", @"\$0"));
                    foreach (string choice in choices)
                        Braces(pattern[..open] + choice + pattern[(close + 1)..], into, level + 1);
                    return;
                }
                into.Add(pattern);
            }

            // ---- walking the list

            private void Subshell(List<Item> commands)
            {
                State saved = _state.Copy();
                int loops = _loops, conditions = _conditions;
                if (++_depth > MaxDepth)
                    throw new Unreadable("commands nested too deeply");
                Walk(commands);
                _depth--;
                _state = saved;
                _loops = loops;
                _conditions = conditions;
            }

            private void Walk(List<Item> items)
            {
                var command = new List<Item>();
                var subshells = new Stack<State>();
                var deferred = new HashSet<string>(StringComparer.Ordinal);
                bool chained = false, either = false, piped = false;
                for (int i = 0; i <= items.Count; i++)
                {
                    Item? item = i < items.Count ? items[i] : null;
                    if (item != null && item.Operator == null)
                    {
                        command.Add(item);
                        continue;
                    }
                    string op = item?.Operator ?? ";";
                    // A line break after && || | only continues the line.
                    if (op == "\n" && command.Count == 0 && i > 0 && items[i - 1].Operator is "&&" or "||" or "|")
                        continue;
                    if (command.Count > 0)
                    {
                        var before = new HashSet<string>(_state.Folders, StringComparer.Ordinal);
                        bool maybe = chained || piped || _loops > 0 || _conditions > 0 || op is "|" or "&";
                        bool negated = command.Any(c => c.Word?.Bare == "!");
                        if (command.Any(c => c.Word?.Bare is "for" or "while" or "until"))
                            ForgetWhatLoopsChange(items, i - command.Count);
                        Simple(command, maybe, piped);
                        command = [];
                        if (!_state.Folders.SetEquals(before))
                        {
                            // Only what follows "&&" knows the folder change happened.
                            if (op == "&&" && !either && !negated && !piped)
                                deferred.UnionWith(before);
                            else
                                _state.Folders.UnionWith(before);
                        }
                    }
                    if (op is ";" or "\n" or "&" or "||")
                    {
                        _state.Folders.UnionWith(deferred);
                        if (op is ";" or "\n" or "&")
                            deferred.Clear();
                    }
                    if (_state.Folders.Count > 16)
                        throw new Unreadable("too many folder changes to follow");

                    if (op == "(")
                        subshells.Push(_state.Copy());
                    else if (op == ")" && subshells.Count > 0)
                        _state = subshells.Pop();
                    piped = op == "|";
                    if (op is "&&" or "||")
                        chained = true;
                    else if (op is ";" or "&" or "\n")
                        chained = either = false;
                    either |= op == "||";
                }
            }

            /// <summary>A later round of a loop sees what the earlier one assigned, so those values are unknown from the start.</summary>
            private void ForgetWhatLoopsChange(List<Item> items, int from)
            {
                foreach (string name in _state.Variables.Keys.ToList())
                {
                    var assigns = new Regex($@"\A{name}(\+?=|\z)");
                    if (items.Skip(Math.Max(0, from)).Any(i => i.Word is { } word && word.Parts.Any(p =>
                            (p.Kind == PartKind.Text && assigns.IsMatch(p.Text))
                            || (p.Kind == PartKind.Number && p.Operator == "=" && p.Text.Split(' ').Contains(name))
                            || (p.Kind == PartKind.Variable && p.Text == name && p.Operator is "=" or ":="))))
                        _state.Variables[name] = null;
                }
            }

            private static readonly Regex Assignment = new(@"\A([A-Za-z_][A-Za-z0-9_]*)(\+?)=");

            private void Simple(List<Item> items, bool maybe, bool readsPipe)
            {
                var words = new List<Word>();
                var redirects = new List<Item>();
                foreach (Item item in items)
                {
                    if (item.Redirect != null)
                        redirects.Add(item);
                    else
                        words.Add(item.Word!);
                }

                int at = 0;
                for (; at < words.Count; at++)
                {
                    switch (words[at].Bare)
                    {
                        case "if": _conditions++; continue;
                        case "fi": _conditions--; continue;
                        case "while" or "until": _loops++; continue;
                        case "done": _loops--; continue;
                        case "then" or "else" or "elif" or "do" or "{" or "}" or "!": continue;
                        case "case" or "esac" or "function" or "select" or "coproc" or "repeat" or "foreach":
                            throw new Unreadable($"a '{words[at].Bare}' statement");
                    }
                    break;
                }

                Value? input = null;
                foreach (Item redirect in redirects)
                {
                    if (redirect.Redirect == "<<")
                    {
                        input = Expand(redirect.Body!);
                        continue;
                    }
                    Value target = Expand(redirect.Word!);
                    if (redirect.Redirect == "<<<")
                    {
                        input = target;
                        continue;
                    }
                    if (redirect.Redirect is ">&" or "<&" && Regex.IsMatch(redirect.Word!.Source, @"\A(\d+-?|-)\z"))
                        continue;
                    if (target.Opaque || (target.Source.Length > 1 && target.Source[0] == '='))
                    {
                        Refuse(target.Source);
                        continue;
                    }
                    foreach (string pattern in target.Patterns)
                        CheckPattern(pattern, redirect.Redirect == "<", Unescape(pattern));
                }

                if (at >= words.Count)
                    return;
                if (words[at].Bare == "for")
                {
                    For(words, at);
                    return;
                }

                // NAME=value in front of a command changes only that command's environment.
                var assignments = new List<Word>();
                while (at < words.Count && words[at].Parts[0] is { Kind: PartKind.Text, Quoted: false } head && Assignment.IsMatch(head.Text))
                    assignments.Add(words[at++]);
                foreach (Word assignment in assignments)
                    Assign(assignment, maybe, at >= words.Count, at < words.Count ? words[at].Bare : null);
                if (at >= words.Count)
                    return;

                bool declares = words[at].Bare is "export" or "declare" or "typeset" or "local" or "readonly";
                if (declares)
                {
                    foreach (Word word in words.Skip(at + 1))
                        if (word.Parts[0] is { Kind: PartKind.Text, Quoted: false } first && Assignment.IsMatch(first.Text))
                            Assign(word, maybe, true, null);
                }
                var values = words.Skip(at).Select(Expand).ToList();
                _declared = declares;
                Command(values, input, readsPipe);
                _declared = false;
            }

            private void For(List<Word> words, int at)
            {
                _loops++;
                if (at + 1 >= words.Count || words[at + 1].Bare is not { } name || !Regex.IsMatch(name, @"\A[A-Za-z_]\w*\z"))
                    throw new Unreadable("a for loop that cannot be read");
                if (name is "HOME" or "PWD" or "OLDPWD" or "PATH" or "IFS" or "CDPATH")
                    throw new Unreadable($"a loop over {name}");
                if (at + 2 >= words.Count || words[at + 2].Bare != "in")
                {
                    _state.Variables[name] = null;
                    return;
                }
                var all = new List<string>();
                bool unknown = false;
                foreach (Value value in words.Skip(at + 3).Select(Expand))
                {
                    unknown |= value.Opaque;
                    foreach (string pattern in value.Patterns)
                    {
                        if (!value.Opaque)
                            CheckArgument(pattern, false, Unescape(pattern));
                        all.Add(pattern);
                    }
                }
                // A file name is only known to be some match of the pattern, which is what is kept.
                _state.Variables[name] = unknown || all.Count > MaxAlternatives ? null : all;
            }

            private static readonly string[] FixedVariables =
            [
                "HOME", "PWD", "OLDPWD", "CDPATH", "BASH_ENV", "ENV", "ZDOTDIR", "SHELLOPTS", "BASHOPTS", "GLOBIGNORE",
                "PROMPT_COMMAND", "PS4", "LD_PRELOAD", "LD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES", "DYLD_LIBRARY_PATH",
                "GIT_DIR", "GIT_WORK_TREE", "GIT_SSH_COMMAND", "GIT_EXTERNAL_DIFF", "GIT_PAGER", "PAGER", "EDITOR",
                "VISUAL", "GIT_EDITOR", "LESSOPEN", "MANPAGER", "path", "fpath", "cdpath", "NULLCMD", "READNULLCMD",
                // Set by the shell itself or evaluated as sums, so an assigned value is not what is read back.
                "UID", "EUID", "PPID", "BASHPID", "SHLVL", "GROUPS", "RANDOM", "SRANDOM", "SECONDS", "LINENO", "EPOCHSECONDS",
                "BASH_REMATCH", "MATCH", "match", "OPTARG", "PIPESTATUS", "DIRSTACK", "BASH_COMMAND", "BASH_SOURCE", "argv",
                "BASH_SUBSHELL", "HISTCMD", "FUNCNAME", "OPTIND", "LINES", "COLUMNS", "HISTSIZE", "SAVEHIST", "TMOUT", "_"
            ];

            /// <summary>"PAGER=cat git log" and "GIT_EDITOR=true git merge" only stop a program from waiting.</summary>
            private static bool SilencesPager(string name, string? value) =>
                name is "PAGER" or "GIT_PAGER" or "MANPAGER" or "EDITOR" or "VISUAL" or "GIT_EDITOR" && value is "" or "cat" or "true" or ":";

            private void Assign(Word word, bool maybe, bool persists, string? program)
            {
                Match match = Assignment.Match(word.Parts[0].Text);
                string name = match.Groups[1].Value;
                var rest = new Word { Source = word.Source };
                rest.Parts.Add(word.Parts[0] with { Text = word.Parts[0].Text[match.Length..] });
                rest.Parts.AddRange(word.Parts.Skip(1));
                Value value = Expand(rest);

                if (FixedVariables.Contains(name))
                {
                    if (!SilencesPager(name, value.Opaque ? null : value.Texts.FirstOrDefault()))
                        Refuse($"changing {name}");
                }
                else if (name == "IFS")
                {
                    if (persists || program != "read")
                        Refuse("changing IFS");
                    return;
                }
                else if (name == "PATH")
                {
                    bool fine = !value.Opaque || word.Parts.All(p => p.Kind == PartKind.Text || p is { Kind: PartKind.Variable, Text: "PATH" or "PWD" });
                    foreach (string entry in value.Texts.SelectMany(v => v.Split(':')))
                        if (entry.Length > 0)
                            CheckPath(entry, false, word.Source);
                    if (!fine)
                        Refuse(word.Source);
                    return;
                }
                else if (!value.Opaque)
                {
                    // What a variable may later be used as is unknown, so its value has to pass as a path now.
                    foreach (string pattern in value.Patterns)
                        CheckArgument(pattern, false, Unescape(pattern));
                }

                if (!persists)
                    return;
                bool grows = match.Groups[2].Value.Length > 0 || (_loops > 0 && word.Parts.Any(p => p.Kind is PartKind.Variable or PartKind.CommandOutput));
                if (value.Opaque || grows)
                {
                    _state.Variables[name] = null;
                    return;
                }
                var values = value.Patterns.ToList();
                if (maybe)
                {
                    if (_state.Variables.TryGetValue(name, out var earlier))
                        values = earlier == null ? null! : earlier.Concat(values).Distinct().ToList();
                    else
                        values.Add("");
                }
                _state.Variables[name] = values;
            }
        }
    }

    // What particular programs do with their arguments.
    internal static partial class PosixCommandScope
    {
        private sealed partial class Walker
        {
            private static readonly string[] ProgramFolders =
                ["/bin", "/sbin", "/usr/bin", "/usr/sbin", "/usr/local/bin", "/usr/local/sbin", "/opt/homebrew/bin", "/opt/homebrew/sbin", "/usr/share/dotnet", "/usr/local/share/dotnet"];

            private bool IsProgramFolder(string path) =>
                path.StartsWith('/') && !path.Split('/').Contains("..") && ProgramFolders.Contains(Normalize(path + "/.."), StringComparer.Ordinal);

            /// <summary>The program's own name, after checking where it is run from. Null when that is not allowed.</summary>
            private string? Program(Value value)
            {
                if (value.Opaque || value.Patterns.Count != 1 || HasWildcard(value.Patterns[0]))
                {
                    Dynamic = true;
                    Refuse(value.Source);
                    return null;
                }
                string name = Unescape(value.Patterns[0]);
                // zsh may read "{cat" as the start of a block.
                if (name.Length == 0 || name[0] is '{' or '}' || name.StartsWith('=') || (name.StartsWith('~') && !name.Contains('/')))
                {
                    Refuse(value.Source);
                    return null;
                }
                string short_ = name[(name.LastIndexOf('/') + 1)..];
                if (_comparison == StringComparison.OrdinalIgnoreCase)
                    short_ = short_.ToLowerInvariant();
                string typed = short_.ToLowerInvariant();
                // "CD" and "/usr/bin/cd" are programs of their own, which do not move the shell.
                if ((name.Contains('/') && typed is "cd" or "chdir" or "pushd" or "popd")
                    || (_comparison == StringComparison.OrdinalIgnoreCase && name != name.ToLowerInvariant() && !name.Contains('/')
                        && typed is "cd" or "chdir" or "pushd" or "popd" or "eval" or "source" or "export" or "set" or "read" or "echo" or "printf" or "test" or "command" or "trap"))
                    Refuse(name);
                if (name.Contains('/') && !IsProgramFolder(name))
                {
                    // A virtual environment's python is a link to the system's: running it is not reading it.
                    bool linked = !name.StartsWith('~') && !name.Split('/').Contains("..")
                        && _state.Folders.All(folder =>
                        {
                            string full = name.StartsWith('/') ? name : folder.TrimEnd('/') + "/" + name;
                            return Under(Normalize(full), _root) && IsProgramFolder(Real(full, 0));
                        });
                    if (!linked)
                        CheckPath(name);
                }
                return short_;
            }

            private bool Literal(Value value, out string text)
            {
                text = "";
                if (value.Opaque || value.Patterns.Count != 1)
                {
                    Refuse(value.Source);
                    return false;
                }
                text = Unescape(value.Patterns[0]);
                return true;
            }

            private void Argument(Value value, bool read = false)
            {
                if (value.Opaque)
                {
                    Refuse(value.Source);
                    return;
                }
                foreach (string pattern in value.Patterns)
                    CheckArgument(pattern, read, Unescape(pattern));
            }

            private void Arguments(List<Value> values, int from = 1)
            {
                foreach (Value value in values.Skip(from))
                    Argument(value);
            }

            private static string Text(Value value) => value.Opaque ? "\0" : Unescape(value.Patterns.FirstOrDefault() ?? "");

            private static bool Has(IEnumerable<string> args, char letter, params string[] longNames) =>
                args.Any(a => (a.Length > 1 && a[0] == '-' && a[1] != '-' && a.Contains(letter)) || longNames.Contains(a));

            private void Nest(string code, State state)
            {
                State saved = _state;
                _state = state;
                if (++_depth > MaxDepth)
                    throw new Unreadable("commands nested too deeply");
                Walk(new Lexer(code, _depth).ReadList(false));
                _depth--;
                _state = saved;
            }

            private void AlsoIn(string folder)
            {
                CheckPath(folder);
                if (Offending != null || folder.Length == 0)
                    return;
                if (folder.StartsWith('~'))
                    folder = _home + folder[1..];
                foreach (string current in _state.Folders.ToList())
                    _state.Folders.Add(Normalize(folder.StartsWith('/') ? folder : current.TrimEnd('/') + "/" + folder));
            }

            private void Command(List<Value> values, Value? input, bool readsPipe)
            {
                if (++_depth > MaxDepth)
                    throw new Unreadable("commands nested too deeply");
                Run(values, input, readsPipe);
                _depth--;
            }

            private void Run(List<Value> values, Value? input, bool readsPipe)
            {
                Spend();
                if (Program(values[0]) is not { } name)
                {
                    Arguments(values);
                    return;
                }
                List<string> args = values.Skip(1).Select(Text).ToList();
                // zsh turns an unquoted "=name" into that program's full path.
                foreach (Value value in values.Skip(1))
                    if (value.Source.Length > 1 && value.Source[0] == '=' && char.IsAsciiLetter(value.Source[1]))
                        Refuse(value.Source);
                Invocations.Add(new Invocation(name, args));
                // These move themselves (git -C, make -C), never the shell.
                HashSet<string>? shellFolders = name is "git" or "make" or "gmake" or "tar" or "npm" or "pnpm" or "yarn" or "cmake" or "ninja" or "go"
                    ? new(_state.Folders, StringComparer.Ordinal) : null;
                // What these start is another process: it cannot move or change this shell.
                State? shell = name is "env" or "nohup" or "timeout" or "gtimeout" or "sudo" or "doas"
                    || (name == "time" && Text(values[0]).Contains('/')) ? _state.Copy() : null;
                // bash's "command cd" moves the shell, zsh's does not: keep both.
                var either = name == "command" ? _state.Folders.ToList() : null;
                Dispatch(name, values, input, readsPipe);
                if (shellFolders != null)
                    _state.Folders = shellFolders;
                if (shell != null)
                    _state = shell;
                if (either != null)
                    _state.Folders.UnionWith(either);
            }

            private void Dispatch(string name, List<Value> values, Value? input, bool readsPipe)
            {

                switch (name)
                {
                    case "command" or "nohup" or "time" or "timeout" or "gtimeout" or "env" or "sudo" or "doas":
                        Wrapper(name, values, input, readsPipe);
                        return;
                    case "cd" or "chdir":
                        ChangeFolder(name, values);
                        return;
                    case "((" or "true" or "false" or ":" or "exit" or "return" or "shift" or "wait" or "sleep" or "seq" or "expr" or "tr" or "pwd":
                        foreach (Value value in values.Skip(1).Where(v => !v.Opaque))
                            foreach (string pattern in value.Patterns.Where(HasWildcard))
                                CheckPattern(pattern, false, Unescape(pattern));
                        return;
                    case "echo" or "printf" or "print":
                        Print(name, values);
                        return;
                    case "test" or "[" or "[[":
                        Test(name, values);
                        return;
                    case "set":
                        for (int i = 1; i < values.Count && Text(values[i]) != "--" && Text(values[i]).Length > 1 && Text(values[i])[0] is '-' or '+'; i++)
                        {
                            string flag = Text(values[i]);
                            if (!Regex.IsMatch(flag, @"\A[-+][abCeEfhmnpTuvx]*o?\z")
                                || (flag.EndsWith('o') && ++i < values.Count && !ShellOption(Text(values[i]))))
                                Refuse($"set {flag}");
                        }
                        return;
                    case "export" or "declare" or "typeset" or "local" or "readonly" or "unset" or "read" or "mapfile" or "readarray" or "getopts" or "let":
                        Variables(name, values);
                        return;
                    case "source" or ".":
                        Source(values);
                        return;
                    case "sh" or "bash" or "zsh" or "dash" or "ksh" or "rbash":
                        Shell(values);
                        return;
                    case "find" or "gfind":
                        Find(values);
                        return;
                    case "grep" or "egrep" or "fgrep" or "rg" or "ggrep":
                        Grep(name, values);
                        return;
                    case "sed" or "gsed":
                        Sed(values);
                        return;
                    case "awk" or "gawk" or "mawk" or "nawk":
                        Awk(values);
                        return;
                    case "git":
                        Git(values);
                        return;
                    case "setopt" or "unsetopt" or "shopt" or "alias" or "unalias" or "emulate" or "autoload" or "enable" or "hash" or "zmodload"
                        or "fc" or "history" or "watch" or "parallel" or "expect" or "script" or "flock" or "chroot" or "nsenter" or "unshare"
                        or "systemd-run" or "screen" or "tmux" or "at" or "batch" or "osascript" or "crontab" or "su" or "pkexec" or "chrt" or "taskset"
                        or "fish" or "csh" or "tcsh" or "pwsh" or "powershell" or "vi" or "vim" or "nvim" or "ex" or "ed" or "emacs" or "gdb" or "lldb" or "runuser" or "setpriv"
                        or "compgen" or "complete" or "compopt" or "bind" or "bindkey" or "zle" or "zstyle" or "zformat" or "zparseopts" or "vared" or "sched"
                        or "functions" or "integer" or "float" or "private" or "zcompile" or "ztie" or "zargs" or "cpio" or "pax"
                        or "eval" or "trap" or "xargs" or "pushd" or "popd" or "builtin" or "exec" or "nice" or "stdbuf" or "setsid" or "busybox" or "xcrun" or "noglob" or "nocorrect" or "-":
                        Dynamic |= name is not ("pushd" or "popd" or "history" or "fc" or "setopt" or "unsetopt" or "shopt" or "crontab" or "at" or "batch" or "osascript" or "su" or "pkexec");
                        Refuse($"{name} (what it runs or changes cannot be checked)");
                        Arguments(values);
                        return;
                }
                if (Regex.IsMatch(name, @"\A(i?python|pypy|node|nodejs|ts-node|tsx|deno|bun|perl|ruby|irb|php|lua|[rR]script|R|julia|jshell|ghci|guile|tclsh|octave)[\d.]*\z"))
                    Interpreter(name, values, input, readsPipe);
                else
                    Other(name, values);
            }

            private void Wrapper(string name, List<Value> values, Value? input, bool readsPipe)
            {
                if (name is "sudo" or "doas")
                    Refuse($"{name} (runs with another account's rights)");
                // Options that take no value, then options that take the next word. Anything else is not guessed at.
                (string flags, string valued) = name switch
                {
                    "command" => ("-p -v -V", ""),
                    "time" => ("-p -l", ""),
                    "timeout" or "gtimeout" => ("--preserve-status --foreground -v --verbose", "-s -k --signal --kill-after"),
                    "env" => ("-i - -0 --ignore-environment", "-u --unset"),
                    "sudo" or "doas" => ("-E -n -H -S -k -b", "-u -g"),
                    _ => ("", "")
                };
                int at = 1;
                while (at < values.Count)
                {
                    if (!Literal(values[at], out string option))
                        return;
                    if (option == "--")
                    {
                        at++;
                        break;
                    }
                    Match assignment = name is "env" or "sudo" ? Regex.Match(option, @"\A([A-Za-z_]\w*)=([\s\S]*)\z") : Match.Empty;
                    if (assignment.Success)
                    {
                        string variable = assignment.Groups[1].Value;
                        if ((FixedVariables.Contains(variable) && !SilencesPager(variable, assignment.Groups[2].Value)) || variable is "PATH" or "IFS")
                            Refuse(option);
                        CheckArgument(Escape(assignment.Groups[2].Value), false, option);
                        at++;
                        continue;
                    }
                    if (name == "env" && option.Contains('='))
                    {
                        Refuse(option);
                        return;
                    }
                    if (!option.StartsWith('-'))
                        break;
                    if (flags.Split(' ').Contains(option))
                    {
                        if (name == "command" && option is "-v" or "-V")
                            return;
                        at++;
                    }
                    else if (valued.Split(' ').Contains(option) && at + 1 < values.Count)
                    {
                        at += 2;
                    }
                    else if (name is "timeout" or "gtimeout" && Regex.IsMatch(option, @"\A(--signal=\w+|--kill-after=[\d.]+[smhd]?|-[sk]\w+)\z"))
                    {
                        at++;
                    }
                    else
                    {
                        Dynamic = true;
                        Refuse($"{name} {option}");
                        Arguments(values, at);
                        return;
                    }
                }
                if (name is "timeout" or "gtimeout")
                {
                    if (at >= values.Count || !Regex.IsMatch(Text(values[at]), @"\A[\d.]+[smhd]?\z"))
                    {
                        Refuse("timeout with a duration that cannot be read");
                        return;
                    }
                    at++;
                }
                if (at < values.Count)
                    Command(values.Skip(at).ToList(), input, readsPipe);
            }

            private void ChangeFolder(string name, List<Value> values)
            {
                if (_loops > 0)
                {
                    Refuse($"{name} inside a loop");
                    return;
                }
                var targets = new List<Value>();
                bool options = true;
                foreach (Value value in values.Skip(1))
                {
                    string text = Text(value);
                    if (options && text == "--")
                        options = false;
                    else if (!(options && text is "-L" or "-P" or "-e" or "-q"))
                        targets.Add(value);
                }
                var before = _state.Folders.ToList();
                var after = new HashSet<string>(StringComparer.Ordinal);
                if (targets.Count > 1 || (targets.Count == 1 && targets[0].Opaque))
                {
                    Refuse(targets[0].Source);
                    return;
                }
                else
                {
                    List<string> paths = targets.Count == 0 ? ["~"] : targets[0].Patterns.Select(Unescape).ToList();
                    if (targets.Count == 1 && targets[0].Patterns.Any(HasWildcard))
                    {
                        Refuse(targets[0].Source);
                        return;
                    }
                    foreach (string path in paths)
                    {
                        if (path == "-")
                        {
                            if (_state.Previous.Count == 0)
                                Refuse($"{name} -");
                            after.UnionWith(_state.Previous);
                            continue;
                        }
                        if (path.Length == 0 || path.StartsWith('+') || path.StartsWith('-'))
                        {
                            Refuse($"{name} {path}");
                            return;
                        }
                        if (!path.StartsWith('/') && !path.StartsWith('.') && !string.IsNullOrEmpty(_environment?.Invoke("CDPATH")))
                        {
                            Refuse($"{name} {path} (CDPATH decides where this goes)");
                            return;
                        }
                        CheckPath(path);
                        if (Offending != null)
                            return;
                        string target = path.StartsWith('~') ? _home + path[1..] : path;
                        foreach (string folder in target.StartsWith('/') ? [""] : before)
                        {
                            string full = target.StartsWith('/') ? target : folder.TrimEnd('/') + "/" + target;
                            after.Add(Normalize(full));
                            after.Add(Real(full, 0));
                        }
                    }
                }
                _state.Previous.UnionWith(before);
                _state.Folders = after.Count > 0 ? after : [.. before];
            }

            private void Print(string name, List<Value> values)
            {
                // zsh's print can also set variables and run what is in its text.
                if (name == "print" && values.Skip(1).TakeWhile(v => Text(v) is { Length: > 1 } t && t[0] == '-').Any(v => !Regex.IsMatch(Text(v), @"\A-[nrlRN-]+\z")))
                    Refuse("print with an option that can do more than print");
                if (name == "printf" && values.Count > 2 && Text(values[1]) == "-v")
                {
                    Assigned(Text(values[2]));
                    return;
                }
                if (name == "printf" && values.Count > 1 && Text(values[1]).StartsWith("-v", StringComparison.Ordinal))
                    Assigned(Text(values[1])[2..]);
                // Printing a path is not using it, but a wildcard lists what is there.
                foreach (Value value in values.Skip(1).Where(v => !v.Opaque))
                    foreach (string pattern in value.Patterns.Where(HasWildcard))
                        CheckPattern(pattern, false, Unescape(pattern));
            }

            /// <summary>A builtin set this variable to something not known here.</summary>
            private void Assigned(string name)
            {
                if (!Regex.IsMatch(name, @"\A[A-Za-z_]\w*\z"))
                    Refuse(name.Replace("\0", "a variable name that cannot be read"));
                else if (FixedVariables.Contains(name) || name is "PATH" or "IFS")
                    Refuse($"changing {name}");
                else
                    _state.Variables[name] = null;
            }

            /// <summary>bash evaluates array subscripts in names and numbers, running what they hold.</summary>
            private bool RunsInsideText(Value value)
            {
                if (value.Opaque || !value.Texts.Any(t => t.Contains("$(", StringComparison.Ordinal) || t.Contains('`')))
                    return false;
                Refuse(value.Source);
                return true;
            }

            private void Variables(string name, List<Value> values)
            {
                bool declares = name is "export" or "declare" or "typeset" or "local" or "readonly";
                for (int i = 1; i < values.Count; i++)
                {
                    Value value = values[i];
                    string text = Text(value);
                    if (_declared && Regex.IsMatch(value.Source, @"\A[A-Za-z_]\w*\+?="))
                        continue;
                    if (value.Opaque)
                    {
                        Refuse(value.Source);
                        continue;
                    }
                    if (RunsInsideText(value))
                        continue;
                    if (text.StartsWith('-') || text.StartsWith('+'))
                    {
                        if (declares && text.IndexOfAny(['n', 'i']) >= 0)
                            Refuse($"{name} {text}");
                        if (name == "read" && text.EndsWith('p') && i + 1 < values.Count)
                            i++;
                        continue;
                    }
                    if (name == "let")
                    {
                        foreach (Match match in Regex.Matches(text, @"[A-Za-z_]\w*"))
                            Assigned(match.Value);
                        if (text.Contains('['))
                            Refuse(value.Source);
                        continue;
                    }
                    int equals = text.IndexOf('=');
                    if (declares && equals < 0)
                        continue;
                    if (name == "getopts" && i == 1)
                        continue;
                    Assigned(equals < 0 ? text : text[..equals].TrimEnd('+'));
                    if (equals >= 0)
                        CheckArgument(Escape(text[(equals + 1)..]), false, text);
                }
                if (name == "read")
                    _state.Variables["REPLY"] = null;
                if (name is "mapfile" or "readarray")
                    _state.Variables["MAPFILE"] = null;
            }

            private void Test(string name, List<Value> values)
            {
                bool numeric = values.Any(v => Text(v) is "-eq" or "-ne" or "-lt" or "-le" or "-gt" or "-ge" or "-v");
                foreach (Value value in values.Skip(1))
                {
                    if (value.Opaque)
                    {
                        // An unknown string may be compared, but not split into more operands or evaluated as a sum.
                        if ((!value.Quoted && name != "[[") || (numeric && name == "[["))
                            Refuse(value.Source);
                    }
                    else if (!RunsInsideText(value))
                    {
                        foreach (string pattern in value.Patterns)
                            if (Unescape(pattern) is not ("]" or "]]" or "!" or "=" or "==" or "!=" or "=~"))
                                CheckArgument(pattern, false, Unescape(pattern));
                    }
                }
            }

            private void Source(List<Value> values)
            {
                if (values.Count < 2 || _loops > 0 || !Literal(values[1], out string path) || path.StartsWith("/dev/", StringComparison.Ordinal))
                {
                    Refuse(values.Count < 2 ? "source" : values[1].Source);
                    return;
                }
                CheckPath(path);
                Arguments(values, 2);
                // The script may set anything.
                foreach (string variable in _state.Variables.Keys.ToList())
                    _state.Variables[variable] = null;
            }

            private void Shell(List<Value> values)
            {
                bool fromText = false, fromInput = false;
                int at = 1;
                for (; at < values.Count; at++)
                {
                    if (!Literal(values[at], out string option))
                        return;
                    if (option is "--version" or "--help")
                        return;
                    if (option == "--")
                    {
                        at++;
                        break;
                    }
                    if (option.Length < 2 || option[0] is not ('-' or '+'))
                        break;
                    if (option.StartsWith("--", StringComparison.Ordinal))
                    {
                        if (option is not ("--login" or "--norc" or "--noprofile" or "--posix"))
                            Refuse(option);
                        continue;
                    }
                    fromText |= option.Contains('c');
                    fromInput |= option.Contains('s');
                    if (option.EndsWith('O') || (option.EndsWith('o') && ++at < values.Count && !ShellOption(Text(values[at]))))
                        Refuse(option);
                }

                // A new shell sees none of this command's unexported variables.
                State child = _state.Copy();
                child.Variables = new(StringComparer.Ordinal);
                if (fromText)
                {
                    if (at >= values.Count || !Literal(values[at], out string code))
                    {
                        Dynamic = true;
                        Refuse("a shell running code that cannot be read");
                        return;
                    }
                    Nest(code, child);
                    Arguments(values, at + 1);
                }
                else if (at < values.Count && !fromInput)
                {
                    if (!Literal(values[at], out string script) || script.StartsWith("/dev/", StringComparison.Ordinal))
                    {
                        Dynamic = true;
                        Refuse(values[at].Source);
                        return;
                    }
                    CheckPath(script);
                    Arguments(values, at + 1);
                }
                else
                {
                    Dynamic = true;
                    Refuse($"{Text(values[0])} reading commands from its input");
                }
            }

            /// <summary>Options that change how a script stops or reports, not how its words are read.</summary>
            private static bool ShellOption(string name) =>
                name is "errexit" or "nounset" or "pipefail" or "xtrace" or "verbose" or "noglob" or "noclobber" or "errtrace" or "functrace" or "monitor" or "posix";

            private void Find(List<Value> values)
            {
                for (int i = 1; i < values.Count; i++)
                {
                    string text = Text(values[i]);
                    if (text is "-name" or "-iname" or "-path" or "-ipath" or "-wholename" or "-iwholename" or "-regex" or "-iregex" or "-lname" or "-printf")
                    {
                        // A pattern to compare names with, not a place to go.
                        if (++i < values.Count && values[i].Opaque && !values[i].Quoted)
                            Refuse(values[i].Source);
                    }
                    else if (text is "-exec" or "-execdir" or "-ok" or "-okdir" or "-L" or "-follow" or "-files0-from")
                    {
                        Dynamic |= text is "-exec" or "-execdir" or "-ok" or "-okdir";
                        Refuse($"find {text}");
                    }
                    else if (text is not ("(" or ")" or "!" or ","))
                        Argument(values[i]);
                }
            }

            private void Grep(string name, List<Value> values)
            {
                bool havePattern = false, follows = false;
                var positional = new List<Value>();
                bool options = true;
                for (int i = 1; i < values.Count; i++)
                {
                    string text = Text(values[i]);
                    if (options && text == "--")
                        options = false;
                    else if (options && !values[i].Opaque && text.Length > 1 && text[0] == '-')
                    {
                        if (name == "rg" && (text.StartsWith("--pre", StringComparison.Ordinal) || text.StartsWith("--hostname-bin", StringComparison.Ordinal)))
                            Refuse(text);
                        if (text == "--follow" || text.StartsWith("--der", StringComparison.Ordinal) || (text[1] != '-' && text.Contains(name == "rg" ? 'L' : 'R')))
                            follows = true;
                        if (text is "-e" or "--regexp" && i + 1 < values.Count)
                        {
                            havePattern = true;
                            Pattern(values[++i]);
                        }
                        else if (text is "-f" or "--file" && i + 1 < values.Count)
                        {
                            havePattern = true;
                            Argument(values[++i], read: true);
                        }
                        else if (text.StartsWith("--regexp=", StringComparison.Ordinal) || (text.StartsWith("-e", StringComparison.Ordinal) && text.Length > 2))
                            havePattern = true;
                        else if (text is "-m" or "-A" or "-B" or "-C" or "-d" or "-D" or "-g" or "--glob" or "-t" or "--type" or "--include" or "--exclude" or "--exclude-dir")
                            i++;
                        else if (text.StartsWith("--", StringComparison.Ordinal) || text.Contains('f'))
                            Argument(values[i]);
                    }
                    else
                        positional.Add(values[i]);
                }
                if (!havePattern && positional.Count > 0 && !(name == "rg" && values.Any(v => Text(v) == "--files")))
                {
                    Pattern(positional[0]);
                    positional.RemoveAt(0);
                }
                foreach (Value file in positional)
                    Argument(file, read: true);
                if (follows)
                    Refuse($"{name} -R (follows links, which may leave the project)");

                void Pattern(Value pattern)
                {
                    if (pattern.Opaque && !pattern.Quoted)
                        Refuse(pattern.Source);
                }
            }

            // Printing, deleting and replacing. Anything else (w, r, e, a, i, c, blocks) is refused.
            private const string SedAddress = @"(?:\d+|\$|/(?:\\.|[^/\\\n])*/)";

            private static readonly Regex SedCommand = new(
                @"\A\s*(?:" + SedAddress + @"(?:\s*,\s*" + SedAddress + @")?)?\s*!?\s*(?:[pdqP=]"
                // A delimiter inside [ ] is read differently by GNU and BSD sed, so it may not be there.
                + @"|s([/|#,:@_])(?:\\.|\[\^?\]?(?:(?!\1)[^\]\\\n])*\]|(?!\1)[^\\\n\[])*\1(?:\\.|(?!\1)[^\\\n])*\1[gpiImM0-9]*)?\s*(?:;|\n|\z)",
                RegexOptions.Compiled);

            private void Sed(List<Value> values)
            {
                var scripts = new List<Value>();
                var files = new List<Value>();
                bool inPlace = false, fromOption = false;
                for (int i = 1; i < values.Count; i++)
                {
                    string text = Text(values[i]);
                    if (values[i].Opaque || text.Length < 2 || text[0] != '-')
                        files.Add(values[i]);
                    else if (text is "-e" or "--expression" && i + 1 < values.Count)
                    {
                        scripts.Add(values[++i]);
                        fromOption = true;
                    }
                    else if (text.StartsWith("-i", StringComparison.Ordinal) && !text.Contains('/'))
                    {
                        inPlace = true;
                        // BSD sed takes the suffix as the next word.
                        if (text == "-i" && i + 1 < values.Count && (Text(values[i + 1]).Length == 0 || Regex.IsMatch(Text(values[i + 1]), @"\A\.\w+\z")))
                            i++;
                    }
                    else if (!Regex.IsMatch(text, @"\A(-[nErsuz]+|--quiet|--silent|--regexp-extended|--posix)\z"))
                        Refuse($"sed {text}");
                }
                if (!fromOption && files.Count > 0)
                {
                    scripts.Add(files[0]);
                    files.RemoveAt(0);
                }
                foreach (Value script in scripts)
                {
                    if (!Literal(script, out string code))
                        continue;
                    int at = 0;
                    while (at < code.Length && SedCommand.Match(code[at..]) is { Success: true, Length: > 0 } command)
                        at += command.Length;
                    if (at < code.Length)
                    {
                        Dynamic = true;
                        Refuse(code);
                    }
                }
                foreach (Value file in files)
                    Argument(file, read: !inPlace);
            }

            /// <summary>An awk program opens, writes and runs things from its own text: only one with no way to do so passes.</summary>
            private void Awk(List<Value> values)
            {
                bool haveProgram = false;
                for (int i = 1; i < values.Count; i++)
                {
                    string text = Text(values[i]);
                    if (text == "-F")
                        i++;
                    else if (text.StartsWith("-F", StringComparison.Ordinal))
                        continue;
                    else if (text.Length > 1 && text[0] == '-')
                    {
                        Dynamic = true;
                        Refuse($"awk {text}");
                    }
                    else if (haveProgram)
                        Argument(values[i], read: true);
                    else
                    {
                        haveProgram = true;
                        if (Literal(values[i], out string program)
                            && (program.IndexOfAny(['"', '<', '>', '|', '@']) >= 0
                                || Regex.IsMatch(program, @"\b(getline|system|ENVIRON|ARGV|ARGC|SYMTAB|PROCINFO)\b")))
                        {
                            Dynamic = true;
                            Refuse(program);
                        }
                    }
                }
            }

            /// <summary>Many other settings are commands that git runs later.</summary>
            private static readonly Regex HarmlessSetting = new(
                @"\A(user\.\w+|color\.[\w.]+|core\.(quotepath|autocrlf|safecrlf|filemode|eol|ignorecase)|init\.defaultBranch|advice\.\w+"
                + @"|remote\.[\w-]+\.(url|fetch)|branch\.[\w/.-]+\.(remote|merge|rebase)|pull\.(rebase|ff)|push\.(default|autoSetupRemote)|merge\.(ff|conflictstyle)|diff\.algorithm)(=[\w @.<>\-]*)?\z",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

            private void Git(List<Value> values)
            {
                int at = 1;
                for (; at < values.Count; at++)
                {
                    string option = Text(values[at]);
                    if (option is "-C" or "--git-dir" or "--work-tree" && at + 1 < values.Count)
                    {
                        if (Literal(values[++at], out string folder))
                            AlsoIn(folder);
                    }
                    else if (option.StartsWith("--git-dir=", StringComparison.Ordinal) || option.StartsWith("--work-tree=", StringComparison.Ordinal))
                        AlsoIn(option[(option.IndexOf('=') + 1)..]);
                    else if (option == "-c" && at + 1 < values.Count)
                    {
                        // Some settings are commands git then runs.
                        if (!Literal(values[++at], out string setting) || !HarmlessSetting.IsMatch(setting))
                            Refuse("git -c " + Text(values[at]));
                    }
                    else if (option is "--no-pager" or "-P" or "-p" or "--paginate" or "--bare" or "--no-optional-locks" or "--version" or "--help")
                        continue;
                    else if (option.StartsWith('-'))
                        Refuse("git " + option);
                    else
                        break;
                }
                if (at >= values.Count)
                    return;
                string sub = Text(values[at]);
                var rest = values.Skip(at + 1).ToList();
                var texts = rest.Select(Text).ToList();
                if (values[at].Opaque || sub is "filter-branch" or "difftool" or "mergetool" or "daemon" or "instaweb" || sub.StartsWith("credential", StringComparison.Ordinal)
                    || (sub == "clone" && texts.Any(t => Regex.IsMatch(t, @"\A-[a-zA-Z]*[uc]")))
                    || (sub == "submodule" && texts.Contains("foreach"))
                    || (sub == "bisect" && texts.Contains("run"))
                    || (sub == "rebase" && texts.Any(t => t.StartsWith("-x", StringComparison.Ordinal) || t.StartsWith("--exec", StringComparison.Ordinal) || t is "-i" or "--interactive"))
                    || (sub == "config" && (texts.Any(t => t is "--global" or "--system" or "-e" or "--edit" or "edit")
                        || (texts.Count(t => !t.StartsWith('-')) > 1 && texts.Any(t => Regex.IsMatch(t, @"\A[\w-]+\.") && !HarmlessSetting.IsMatch(t)))))
                    || texts.Any(t => Regex.IsMatch(t, @"\A(--upl|--rece|--exe|--conf|--ope|--ext-)") || (sub == "grep" && t.StartsWith("-O", StringComparison.Ordinal))))
                {
                    Refuse($"git {sub} {string.Join(' ', texts)}".Replace("\0", "?"));
                    return;
                }
                bool takesMessage = sub is "commit" or "tag" or "merge" or "stash" or "notes";
                for (int i = 0; i < rest.Count; i++)
                {
                    string text = texts[i];
                    if (takesMessage && Regex.IsMatch(text, @"\A(-[a-zA-Z]*m|--message)\z") && i + 1 < rest.Count)
                    {
                        // A message is only stored, never opened.
                        if (rest[++i].Opaque && !rest[i].Quoted)
                            Refuse(rest[i].Source);
                    }
                    else if (takesMessage && (text.StartsWith("--message=", StringComparison.Ordinal) || text.StartsWith("-m", StringComparison.Ordinal)))
                        continue;
                    else if (sub is "log" or "diff" or "show" && Regex.IsMatch(text, @"\A(-[SG].|--(grep|format|pretty|author)=)"))
                        continue;
                    else
                        Argument(rest[i]);
                }
            }

            private void Interpreter(string name, List<Value> values, Value? input, bool readsPipe)
            {
                bool python = name.StartsWith("py", StringComparison.Ordinal) || name.StartsWith("ipy", StringComparison.Ordinal);
                // The options that take code from the command line itself.
                string inline = python ? @"\A-[a-zA-Z]*c"
                    : name.StartsWith("node", StringComparison.Ordinal) || name is "deno" or "bun" or "ts-node" or "tsx" ? @"\A(-e|-p|-pe|--eval|--print)(=|\z)"
                    : name.StartsWith("php", StringComparison.Ordinal) ? @"\A-[rBRE]"
                    : @"\A-[a-zA-Z0-9]*[eE]";
                bool script = false, module = false, output = false;
                for (int i = 1; i < values.Count; i++)
                {
                    string text = Text(values[i]);
                    if (script || module)
                    {
                        // A script may be handed an attached file to read; a value for an output option may not be one.
                        Argument(values[i], read: script && !output);
                        output = Regex.IsMatch(text, @"\A(-o|--?[\w-]*(out|dest|save|write)[\w-]*)\z", RegexOptions.IgnoreCase);
                        continue;
                    }
                    if (values[i].Opaque)
                    {
                        Refuse(values[i].Source);
                        return;
                    }
                    if (text is "--version" or "-V" or "--help")
                        return;
                    // "-m name", "-mname" and "-Im name" are all the same.
                    Match moduleOption = python ? Regex.Match(text, @"\A-[abd-ln-zA-Z]*m(.*)\z", RegexOptions.Singleline) : Match.Empty;
                    bool attached = moduleOption.Groups[1].Length > 0;
                    string moduleName = attached ? moduleOption.Groups[1].Value : moduleOption.Success && i + 1 < values.Count ? Text(values[i + 1]) : "";
                    if ((Regex.IsMatch(text, inline) && !attached) || text.Contains("data:", StringComparison.Ordinal) || (name is "deno" or "bun" && text == "eval")
                        || moduleName is "timeit" or "pdb" or "code" or "idlelib" or "IPython"
                        || (name.StartsWith("perl", StringComparison.Ordinal) && Regex.IsMatch(text, @"\A-[mMd]") && !Regex.IsMatch(text, @"\A-[mM][\w:]+(=[\w,:]*)?\z")))
                    {
                        Dynamic = true;
                        Refuse($"{name} {text} (runs code typed into the command)");
                        return;
                    }
                    if (moduleOption.Success)
                    {
                        if (!attached && i + 1 < values.Count)
                            Argument(values[++i]);
                        module = true;
                    }
                    else if (text == "-")
                        break;
                    else if (python && text is "-W" or "-X")
                        i++;
                    else if (text.Length > 1 && text[0] == '-')
                        Argument(values[i]);
                    else if (name is "deno" or "bun" && i == 1 && Regex.IsMatch(text, @"\A(run|test|build|install|lint|fmt|check|task|add|remove|x)\z"))
                        continue;
                    else
                    {
                        if (text.StartsWith("/dev/", StringComparison.Ordinal))
                            Refuse(text);
                        Argument(values[i]);
                        script = true;
                    }
                }
                if (!script && !module && (input != null || readsPipe))
                {
                    Dynamic = true;
                    Refuse($"{name} reading code from its input");
                }
            }

            private void Other(string name, List<Value> values)
            {
                List<string> args = values.Skip(1).Select(Text).ToList();
                var positional = args.Where(a => !a.StartsWith('-')).ToList();
                bool Option(string pattern) => args.Any(a => Regex.IsMatch(a, pattern));

                // Long options may be shortened, so only their beginning counts. A list of files is text that is not seen here.
                if ((name is "sort" or "wc" or "du" or "rsync" && Option(@"\A--fi(l|\z)"))
                    || (name == "tar" && (Option(@"\A(-[a-zA-Z]*[PIFT]|--(ab|to|ch|us|rs|rm|in|new-|fi))")
                        || (args.Count > 0 && !args[0].StartsWith('-') && args[0].IndexOfAny(['P', 'I', 'F', 'T']) >= 0 && args[0].IndexOfAny(['c', 'x', 't']) >= 0)))
                    || (name == "rsync" && Option(@"\A(-[a-zA-Z]*e|--rsh|--rsync-path)"))
                    || (name is "ssh" or "scp" or "sftp" && args.Any(a => a.Contains("Command", StringComparison.OrdinalIgnoreCase)))
                    || (name == "sort" && Option(@"\A--co"))
                    || (name == "zip" && Option(@"\A(-TT|--unz|-[a-zA-Z]*@|--names-stdin)"))
                    || (name == "jobs" && Option(@"\A-[a-z]*x"))
                    || (name == "man" && Option(@"\A(-P|--pager|-H|--html)"))
                    || (name is "make" or "gmake" && Option(@"\A(--eval|-E)")))
                {
                    Refuse($"{name} {string.Join(' ', args)}".Replace("\0", "?"));
                    return;
                }

                if ((name is "make" or "gmake" && args.Any(a => a.Contains("$(", StringComparison.Ordinal)))
                    || (name == "split" && Option(@"\A--f"))
                    || (name == "sqlite3" && args.Any(a => a.StartsWith('.') && a.Contains(' ')))
                    || (name is "psql" or "mysql" && args.Any(a => a.Contains("\\!", StringComparison.Ordinal)))
                    || (name is "less" or "more" && Option(@"\A\+.*!"))
                    || (name is "swift" or "julia" or "elixir" or "groovy" or "scala" or "clojure" or "tclsh" && Option(@"\A(-e|-E|--eval)\z"))
                    // A makefile from the command's own input.
                    || (name is "make" or "gmake" && Option(@"\A(-f|--file=|--makefile=)?(-|/dev/.*)\z"))
                    || (name is "npm" or "npx" or "pnpm" or "yarn" && Option(@"\A(-c|--call)(=|\z)"))
                    || (name == "jq" && Option(@"\b(import|include)\b")))
                {
                    Dynamic = true;
                    Refuse($"{name} {string.Join(' ', args)}".Replace("\0", "?"));
                    return;
                }

                // "poetry run python -c ...", "strace sh -c ...": code handed to a shell or interpreter through another program.
                for (int i = 0; i < args.Count; i++)
                {
                    if (Regex.IsMatch(args[i][(args[i].LastIndexOf('/') + 1)..], @"\A(sh|bash|zsh|dash|ksh|fish|python[\d.]*|node|perl|ruby|php|pwsh)\z")
                        && args.Skip(i + 1).Any(a => Regex.IsMatch(a, @"\A(-[a-zA-Z]*[ceE]|--eval(=.*)?|--print(=.*)?)\z")))
                    {
                        Dynamic = true;
                        Refuse($"{name} {string.Join(' ', args)}".Replace("\0", "?"));
                        return;
                    }
                }

                // Options that move the program to another folder before it reads its other arguments.
                if (name is "make" or "gmake" or "tar" or "npm" or "pnpm" or "yarn" or "cmake" or "ninja" or "go")
                {
                    for (int i = 0; i < args.Count; i++)
                    {
                        if (args[i] is "-C" or "--directory" or "--prefix" or "--dir" or "--cwd" && i + 1 < args.Count && args[i + 1] != "\0")
                            AlsoIn(args[i + 1]);
                        else if (Regex.Match(args[i], @"\A(?:-C|--directory=|--prefix=|--cwd=)(.+)\z") is { Success: true } attached)
                            AlsoIn(attached.Groups[1].Value);
                    }
                }

                bool links = (name == "ln" && Has(args, 's', "--symbolic")) || (name == "cp" && Has(args, 's', "--symbolic-link"));
                if (links)
                {
                    // Where such a link ends up pointing depends on where it lies, which may change.
                    if (_loops > 0 || positional.Any(a => a.Split('/').Contains("..")))
                        Refuse($"{name} -s with '..' or in a loop");
                    foreach (string target in positional.Take(Math.Max(0, positional.Count - 1)))
                        if (positional[^1].Contains('/') && !target.StartsWith('/') && target != "\0")
                            CheckPath(positional[^1][..(positional[^1].LastIndexOf('/') + 1)] + target);
                }

                bool follows = name switch
                {
                    "cp" or "du" => Has(args, 'L', "--dereference"),
                    "rsync" => Has(args, 'L', "--copy-links", "--copy-dirlinks", "--copy-unsafe-links") || Has(args, 'k'),
                    "ls" => Has(args, 'L', "--dereference") && Has(args, 'R', "--recursive"),
                    "tar" => Has(args, 'h', "--dereference"),
                    "zip" => Has(args, 'r', "--recurse-paths") && !Has(args, 'y', "--symlinks"),
                    "diff" => Has(args, 'r', "--recursive"),
                    "chmod" or "chown" or "chgrp" => Has(args, 'L'),
                    _ => false
                };
                if (follows)
                    Refuse($"{name} (follows links, which may leave the project)");

                bool reader = name is "cat" or "head" or "tail" or "less" or "more" or "wc" or "file" or "stat" or "md5sum" or "sha1sum" or "sha256sum"
                        or "sha512sum" or "shasum" or "md5" or "cksum" or "diff" or "cmp" or "comm" or "cut" or "strings" or "nl" or "tac" or "od" or "hexdump"
                    || (name == "sort" && !Has(args, 'o') && !Option(@"\A--output"))
                    || (name is "uniq" or "xxd" && positional.Count == 1);
                bool build = name is "dotnet" or "msbuild";
                for (int i = 1; i < values.Count; i++)
                {
                    string text = args[i - 1];
                    if ((name == "cut" && text.StartsWith("-d", StringComparison.Ordinal)) || (name == "sort" && text.StartsWith("-t", StringComparison.Ordinal))
                        || (name == "column" && text.StartsWith("-s", StringComparison.Ordinal)))
                    {
                        // The next or attached word is a separator, not a file.
                        if (text.Length == 2)
                            i++;
                    }
                    else if (name == "date" && text.StartsWith('+'))
                        continue;
                    else if (build && Regex.Match(text, @"\A[/-](p|property|t|target|v|verbosity|m|maxcpucount|nologo|clp|consoleloggerparameters|bl|restore|warnaserror|nowarn)(:|\z)") is { Success: true } property)
                        CheckArgument(Escape(text[property.Length..]), false, text);
                    else
                        Argument(values[i], read: reader);
                }
                _linked |= links;
            }
        }

        // ------------------------------------------------------------------ risk

        private static readonly Regex ForkBomb = new(@"([\w:]+)\s*\(\s*\)\s*\{[^}]*\b?\1\s*\|\s*\1\s*&", RegexOptions.Compiled);

        private static readonly Regex DownloadToShell = new(
            @"(?<![\w-])(curl|wget)\b[^\n;]*\|\s*(sudo\s+)?((/usr)?/bin/)?(sh|bash|zsh|dash|python[\d.]*|perl|ruby|node)\b", RegexOptions.Compiled);

        private static readonly Regex Secrets = new(
            @"(\.ssh\b|\bid_(rsa|ed25519|ecdsa)\b|\.(bash|zsh)_history\b|\.aws/credentials|\.netrc\b|/etc/(shadow|sudoers)|Library/Keychains|\.gnupg\b|\bgit[ -]credential|\bgh\s+auth\s+(token|status))", RegexOptions.Compiled);

        private static string? Judge(string command, Walker walker, bool isUnscoped, string? scopeRoot)
        {
            const string processes = "modifies system processes, services, or execution policy";
            const string system = "alters system settings, permissions, accounts, or scheduled tasks";
            const string software = "installs or removes system-wide software";

            if (ForkBomb.IsMatch(command))
                return "is a fork bomb";
            if (DownloadToShell.IsMatch(command))
                return "pipes network content into a shell interpreter";
            if (Secrets.IsMatch(command) || walker.Invocations.Any(i => i.Name is "history" or "fc"))
                return "reads shell history, SSH keys, or stored credentials";

            foreach (Invocation call in walker.Invocations)
            {
                string name = call.Name;
                List<string> args = call.Arguments;
                var positional = args.Where(a => !a.StartsWith('-')).ToList();
                string first = positional.FirstOrDefault() ?? "";
                bool Arg(params string[] any) => args.Any(any.Contains);
                bool Flag(char letter) => args.Any(a => a.Length > 1 && a[0] == '-' && a[1] != '-' && a.Contains(letter));

                if (name is "kill" or "pkill" or "killall" or "systemctl" or "service" or "launchctl" or "shutdown" or "reboot" or "halt" or "poweroff" or "init" or "telinit" or "loginctl")
                    return processes;
                if (name is "sudo" or "su" or "doas" or "pkexec" or "crontab" or "at" or "batch" or "osascript" or "security" or "visudo" or "useradd" or "userdel"
                        or "usermod" or "passwd" or "dscl" or "mount" or "umount" or "sysctl" or "dd" or "diskutil" or "fdisk" or "parted" or "csrutil" or "spctl" or "nvram"
                        or "scutil" or "networksetup" or "pmset" or "iptables" or "ufw" or "firewall-cmd" or "setfacl" or "chattr" or "systemd-run"
                    || name.StartsWith("mkfs", StringComparison.Ordinal)
                    || (name == "defaults" && first is "write" or "delete" or "import" or "rename")
                    || (name is "chmod" or "chown" or "chgrp" && (Flag('R') || Arg("--recursive"))))
                    return system;
                if (name is "apt" or "apt-get" or "aptitude" or "dnf" or "yum" or "pacman" or "apk" or "zypper" or "brew" or "port" or "snap" or "flatpak" or "dpkg" or "rpm" or "nix-env" or "installer" or "softwareupdate"
                    && first is not ("list" or "search" or "show" or "info"))
                    return software;
                if ((name is "npm" or "pnpm" or "yarn" && Arg("-g", "--global") && first is "install" or "i" or "add" or "uninstall" or "remove" or "rm" or "update")
                    || (name is "gem" or "cargo" or "pipx" && first is "install" or "uninstall")
                    || (name == "dotnet" && first is "tool" or "workload" && Arg("install", "uninstall", "update") && (first == "workload" || Arg("-g", "--global"))))
                    return software;
                if ((name is "npm" or "pnpm" or "yarn" or "pip" or "pip3" && first is "uninstall" or "remove" or "rm")
                    || (name.StartsWith("python", StringComparison.Ordinal) && Arg("pip") && Arg("uninstall")))
                    return "uninstalls packages";

                if (name == "git")
                {
                    int at = 0;
                    while (at < args.Count && args[at].StartsWith('-'))
                        at += args[at] is "-C" or "-c" or "--git-dir" or "--work-tree" ? 2 : 1;
                    string sub = at < args.Count ? args[at] : "";
                    var rest = args.Skip(at + 1).ToList();
                    if (sub is "push" or "rebase" or "filter-branch" or "restore" or "update-ref"
                        || (sub == "reset" && rest.Any(a => a is "--hard" or "--merge" or "--keep"))
                        || (sub == "clean" && rest.Any(a => a == "--force" || Regex.IsMatch(a, @"\A-[a-zA-Z]*f")))
                        || (sub == "branch" && (rest.Contains("-D") || (rest.Contains("--delete") && rest.Contains("--force"))))
                        || (sub == "checkout" && rest.Any(a => a is "--" or "." or "-f" or "--force"))
                        || (sub == "switch" && rest.Any(a => a is "-f" or "--force" or "--discard-changes"))
                        || (sub == "stash" && rest.FirstOrDefault() is "drop" or "clear")
                        || (sub == "reflog" && rest.Contains("expire")))
                        return "runs a potentially destructive or remote-mutating git operation";
                }

                if (name is "nc" or "ncat" or "netcat" or "socat" or "ssh" or "scp" or "sftp" or "ftp" or "telnet"
                    || (name == "rsync" && positional.Any(a => a.Contains(':'))))
                    return "makes external network requests or downloads content";
                if (name is "curl" or "wget")
                {
                    var urls = args.Where(a => a.Contains("://", StringComparison.Ordinal)).ToList();
                    if (urls.Count == 0 || !urls.All(IsLoopbackUrl))
                        return "makes external network requests or downloads content";
                }

                bool deletes = name is "rm" or "rmdir" or "unlink" or "shred" or "srm" or "trash"
                    || (name is "find" or "gfind" && Arg("-delete"));
                if (deletes)
                {
                    if (isUnscoped)
                        return "deletes files without a confined project folder";
                    bool everything = name is "find" or "gfind"
                        ? !Arg("-name", "-iname", "-path", "-ipath", "-regex", "-newer", "-mtime", "-mmin", "-size", "-empty", "-type")
                        : positional.Any(a => IsWholeProject(a, scopeRoot));
                    if (everything || positional.Any(a => a.Split('/').Contains(".git")))
                        return "targets the project root, wildcards, or repository metadata for deletion";
                }

                if (isUnscoped && name is "mv" or "truncate")
                    return "modifies or clears files without a confined project folder";
                if (isUnscoped && name is "pip" or "pip3" or "npm" or "pnpm" or "yarn" && first is "install" or "i" or "add")
                    return "installs packages without a confined project folder";
            }

            if (walker.Dynamic)
                return "runs dynamically evaluated or encoded shell code";
            if (walker.Unparsed)
                return $"could not be understood well enough to approve ({walker.Offending})";
            return null;
        }

        private static bool IsLoopbackUrl(string argument)
        {
            // "--url=http://..." carries the address after the "=".
            string url = Regex.Replace(argument, @"\A-[\w\-]+=", "");
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Host is "localhost" or "127.0.0.1" or "[::1]";
        }

        private static bool IsWholeProject(string target, string? scopeRoot)
        {
            // "*", "./*", "dir/.." and the like all mean everything; "build/*" does not.
            string path = target.TrimEnd('/');
            while (path.EndsWith("/*", StringComparison.Ordinal) || path.EndsWith("/.*", StringComparison.Ordinal))
                path = path[..path.LastIndexOf('/')].TrimEnd('/');
            while (path.StartsWith("./", StringComparison.Ordinal))
                path = path[2..].TrimStart('/');
            return path is "" or "." or ".." or "*" or ".*" or "~" or "\0"
                || path.EndsWith("/..", StringComparison.Ordinal)
                || (scopeRoot != null && path == scopeRoot.TrimEnd('/'));
        }
    }
}
