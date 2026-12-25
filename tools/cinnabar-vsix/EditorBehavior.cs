using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.BraceCompletion;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace Cinnabar.Tools
{
    // Use Visual Studio's native paired-delimiter sessions, including overtype,
    // undo and paired deletion. Angle brackets are deliberately not paired:
    // they are also comparison operators in Cinnabar.
    [Export(typeof(IBraceCompletionContextProvider))]
    [ContentType("Cinnabar")]
    [BracePair('(', ')')]
    [BracePair('[', ']')]
    [BracePair('{', '}')]
    [BracePair('"', '"')]
    [BracePair('\'', '\'')]
    internal sealed class CinnabarBracePairs : IBraceCompletionContextProvider
    {
        public bool TryCreateContext(ITextView textView, SnapshotPoint openingPoint,
            char openingBrace, char closingBrace, out IBraceCompletionContext context)
        {
            context = null;
            if (!IsCode(openingPoint)) return false;
            context = new CinnabarBraceContext();
            return true;
        }

        private static bool IsCode(SnapshotPoint point)
        {
            string text = point.Snapshot.GetText(0, point.Position);
            bool lineComment = false, blockComment = false;
            char quote = '\0';
            for (int i = 0; i < text.Length; ++i)
            {
                char ch = text[i], next = i + 1 < text.Length ? text[i + 1] : '\0';
                if (lineComment)
                {
                    if (ch == '\n') lineComment = false;
                    continue;
                }
                if (blockComment)
                {
                    if (ch == '*' && next == '/') { blockComment = false; ++i; }
                    continue;
                }
                if (quote != '\0')
                {
                    if (ch == '\\') ++i;
                    else if (ch == quote || ch == '\n') quote = '\0';
                    continue;
                }
                if (ch == '/' && next == '/') { lineComment = true; ++i; }
                else if (ch == '/' && next == '*') { blockComment = true; ++i; }
                else if (ch == '"' || ch == '\'') quote = ch;
            }
            return !lineComment && !blockComment && quote == '\0';
        }
    }

    internal sealed class CinnabarBraceContext : IBraceCompletionContext
    {
        public void Start(IBraceCompletionSession session) { }
        public void Finish(IBraceCompletionSession session) { }
        public bool AllowOverType(IBraceCompletionSession session) { return true; }

        public void OnReturn(IBraceCompletionSession session)
        {
            if (session.OpeningBrace != '{') return;
            var buffer = session.SubjectBuffer;
            var snapshot = buffer.CurrentSnapshot;
            if (session.OpeningPoint == null || session.ClosingPoint == null ||
                session.TextView.TextBuffer != buffer) return;
            var opening = session.OpeningPoint.GetPoint(snapshot).GetContainingLine();
            int close = session.ClosingPoint.GetPoint(snapshot).Position;
            // The session normally tracks the position after the closing brace.
            if (close > 0 && snapshot[close - 1] == '}') --close;
            if (close >= snapshot.Length || snapshot[close] != '}') return;
            var closing = snapshot.GetLineFromPosition(close);
            if (closing.LineNumber <= opening.LineNumber) return;
            string existing = snapshot.GetText(closing.Start.Position, close - closing.Start.Position);
            if (!string.IsNullOrWhiteSpace(existing)) return;
            string openText = opening.GetText();
            int first = 0;
            while (first < openText.Length && (openText[first] == ' ' || openText[first] == '\t')) ++first;
            string outerIndent = openText.Substring(0, first);
            var options = session.TextView.Options;
            int indentSize = Math.Max(1, options.GetOptionValue(DefaultOptions.IndentSizeOptionId));
            int tabSize = Math.Max(1, options.GetOptionValue(DefaultOptions.TabSizeOptionId));
            bool spaces = options.GetOptionValue(DefaultOptions.ConvertTabsToSpacesOptionId);
            string step = spaces ? new string(' ', indentSize) :
                new string('\t', indentSize / tabSize) + new string(' ', indentSize % tabSize);
            string bodyIndent = outerIndent + step;
            string newline = opening.GetLineBreakText();
            if (newline.Length == 0) newline = Environment.NewLine;
            int start = closing.Start.Position;
            using (var edit = buffer.CreateEdit())
            {
                edit.Replace(start, close - start, bodyIndent + newline + outerIndent);
                var updated = edit.Apply();
                session.TextView.Caret.MoveTo(new SnapshotPoint(updated, start + bodyIndent.Length));
            }
        }
    }

    [Export(typeof(ISmartIndentProvider))]
    [ContentType("Cinnabar")]
    internal sealed class CinnabarIndentProvider : ISmartIndentProvider
    {
        public ISmartIndent CreateSmartIndent(ITextView textView)
        {
            return new CinnabarIndent(textView);
        }
    }

    internal sealed class CinnabarIndent : ISmartIndent
    {
        private readonly ITextView view;
        private ITextSnapshot cachedSnapshot;
        private readonly List<int> depths = new List<int>();

        internal CinnabarIndent(ITextView view) { this.view = view; }

        // Scan each snapshot once. Braces in comments and quoted literals are
        // not structural. Parentheses and brackets contribute continuation indent.
        private void Update(ITextSnapshot snapshot)
        {
            if (ReferenceEquals(cachedSnapshot, snapshot)) return;
            cachedSnapshot = snapshot;
            depths.Clear();
            var delimiters = new Stack<char>();
            bool blockComment = false;
            char quote = '\0';
            for (int lineNumber = 0; lineNumber < snapshot.LineCount; ++lineNumber)
            {
                string line = snapshot.GetLineFromLineNumber(lineNumber).GetText();
                int start = 0;
                while (start < line.Length && char.IsWhiteSpace(line[start])) ++start;
                int depth = delimiters.Count;
                if (!blockComment && quote == '\0')
                {
                    // Align one or more leading closing delimiters with their
                    // respective opening lines rather than the enclosed body.
                    var open = delimiters.ToArray();
                    for (int i = start, j = 0; i < line.Length && j < open.Length; ++i)
                    {
                        if (char.IsWhiteSpace(line[i])) continue;
                        if (!Matches(open[j], line[i])) break;
                        --depth;
                        ++j;
                    }
                }
                depths.Add(Math.Max(0, depth));
                for (int i = 0; i < line.Length; ++i)
                {
                    char ch = line[i], next = i + 1 < line.Length ? line[i + 1] : '\0';
                    if (blockComment)
                    {
                        if (ch == '*' && next == '/') { blockComment = false; ++i; }
                        continue;
                    }
                    if (quote != '\0')
                    {
                        if (ch == '\\') ++i;
                        else if (ch == quote) quote = '\0';
                        continue;
                    }
                    if (ch == '/' && next == '/') break;
                    if (ch == '/' && next == '*') { blockComment = true; ++i; continue; }
                    if (ch == '"' || ch == '\'') { quote = ch; continue; }
                    if (ch == '{' || ch == '(' || ch == '[') delimiters.Push(ch);
                    else if (delimiters.Count > 0 && Matches(delimiters.Peek(), ch)) delimiters.Pop();
                }
                // A missing quote should not make subsequent lines permanently
                // lose their indentation while the user is typing.
                quote = '\0';
            }
        }

        private static bool Matches(char opening, char closing)
        {
            return (opening == '{' && closing == '}') ||
                   (opening == '(' && closing == ')') ||
                   (opening == '[' && closing == ']');
        }

        public int? GetDesiredIndentation(ITextSnapshotLine line)
        {
            Update(line.Snapshot);
            int size = view.Options.GetOptionValue(DefaultOptions.IndentSizeOptionId);
            return depths[line.LineNumber] * Math.Max(1, size);
        }

        public void Dispose()
        {
            cachedSnapshot = null;
            depths.Clear();
        }
    }
}
