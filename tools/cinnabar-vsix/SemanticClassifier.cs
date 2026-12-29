using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Utilities;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;

namespace Cinnabar.Tools
{
    internal sealed class SemanticPacket
    {
        internal string Fingerprint;
        internal string[] Legend;
        internal int[] Data;
        // null means an older server that did not publish folding ranges.
        // An empty array from a current server is authoritative.
        internal JArray FoldingRanges;
        internal long Revision;
        internal bool Complete;

        internal static string Hash(string text)
        {
            ulong hash = 14695981039346656037UL;
            unchecked
            {
                foreach (byte value in Encoding.UTF8.GetBytes(text))
                {
                    hash ^= value;
                    hash *= 1099511628211UL;
                }
            }
            return hash.ToString(CultureInfo.InvariantCulture);
        }
    }

    // One cache and weak subscription per opened path. The VS LSP client owns
    // document synchronization; this code only renders compiler responses.
    internal sealed class SemanticNotifications
    {
        private static readonly ConcurrentDictionary<string, SemanticPacket> packets =
            new ConcurrentDictionary<string, SemanticPacket>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, WeakReference<SemanticClassifier>> listeners =
            new ConcurrentDictionary<string, WeakReference<SemanticClassifier>>(StringComparer.OrdinalIgnoreCase);

        internal static void Register(string path, SemanticClassifier classifier)
        {
            listeners[path] = new WeakReference<SemanticClassifier>(classifier);
            if (packets.TryGetValue(path, out var packet)) classifier.Apply(packet);
        }

        [JsonRpcMethod("cinnabar/semanticTokens", UseSingleObjectParameterDeserialization = true)]
        public async Task ReceiveTokensAsync(JObject message)
        {
            if (ActiveConnection == null) return;
            if (!Uri.TryCreate(message.Value<string>("uri"), UriKind.Absolute, out var uri) || !uri.IsFile) return;
            string path = uri.LocalPath;
            bool closed = message.Value<bool?>("closed") == true;
            SemanticPacket packet = null;
            if (!closed)
            {
                packet = new SemanticPacket
                {
                    Fingerprint = message.Value<string>("fingerprint"),
                    Legend = message["legend"]?.ToObject<string[]>(),
                    Data = message["data"]?.ToObject<int[]>(),
                    FoldingRanges = message["foldingRanges"] as JArray,
                    Revision = message.Value<long>("revision"),
                    Complete = message.Value<bool?>("complete") ?? true
                };
                if (packet.Fingerprint == null || packet.Legend == null || packet.Data == null || packet.Data.Length % 5 != 0) return;
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (ActiveConnection == null) return;
            if (closed) packets.TryRemove(path, out _);
            else
            {
                if (packets.TryGetValue(path, out var latest) &&
                    (latest.Revision > packet.Revision ||
                     (latest.Revision == packet.Revision && latest.Complete && !packet.Complete))) return;
                packets[path] = packet;
            }
            if (listeners.TryGetValue(path, out var weak))
            {
                if (weak.TryGetTarget(out var classifier)) classifier.Apply(packet);
                else listeners.TryRemove(path, out _);
            }

        }

        // The target belongs to exactly one RPC. VS itself registers all
        // attributed methods before starting to listen. Bind only the identity
        // after attachment; do not mutate the running RPC configuration.
        private JsonRpc connection;
        private int retired;
        internal void Bind(JsonRpc source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var previous = Interlocked.CompareExchange(ref connection, source, null);
            if (previous != null && !ReferenceEquals(previous, source))
                throw new InvalidOperationException("Notification target already belongs to another connection.");
        }
        internal void Retire() => Interlocked.Exchange(ref retired, 1);
        private JsonRpc ActiveConnection => Volatile.Read(ref retired) == 0 ? Volatile.Read(ref connection) : null;

        [JsonRpcMethod("cinnabar/configurationsChanged", UseSingleObjectParameterDeserialization = true)]
        public void ReceiveConfigurations(JObject message)
        {
            var source = ActiveConnection;
            if (source != null) BuildCommands.SetConfigurations(source, message);
        }

        private string lastBuildOutput;
        private long lastBuildSequence;
        [JsonRpcMethod("cinnabar/buildDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public async Task ReceiveBuildDiagnosticsAsync(JObject message)
        {
            if (ActiveConnection == null) return;
            var combined = new JArray();
            foreach (var target in message["targets"] as JArray ?? new JArray())
            {
                var json = target.Value<string>("diagnostics");
                try
                {
                    var items = string.IsNullOrWhiteSpace(json) ? null : JObject.Parse(json)["diagnostics"] as JArray;
                    if (items != null && items.Count != 0)
                        foreach (var item in items) combined.Add(item.DeepClone());
                    else if (target.Value<bool?>("success") == false)
                        combined.Add(new JObject
                        {
                            ["severity"] = "error", ["code"] = "CAT",
                            ["message"] = "[" + target.Value<string>("target") + "] " +
                                (string.IsNullOrWhiteSpace(target.Value<string>("message")) ? "Build failed." : target.Value<string>("message"))
                        });
                }
                catch (Exception ex) { CrucibleOutput.Write("Invalid build diagnostics: " + ex.Message); }
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (ActiveConnection == null) return;
            var sequence = message.Value<long?>("sequence") ?? 0;
            if (sequence != 0 && sequence <= lastBuildSequence) return;
            lastBuildSequence = sequence;
            var diagnostics = new JObject { ["diagnostics"] = combined }.ToString();
            if (lastBuildOutput != diagnostics)
            {
                CrucibleOutput.WriteDiagnostics(diagnostics);
                lastBuildOutput = diagnostics;
            }
            BuildCommands.MarkAutomaticDiagnostics();
            await CrucibleOutput.ReplaceBuildErrorsAsync(diagnostics);
        }

        // The daemon owns save-triggered builds and coalescing. Observe the
        // published result here; never issue a second build from the editor.
        [JsonRpcMethod("cinnabar/saveBuild", UseSingleObjectParameterDeserialization = true)]
        public void ReceiveSaveBuild(JObject message)
        {
            if (ActiveConnection == null) return;
            var target = message.Value<string>("target");
            var status = message.Value<string>("message");
            var prefix = string.IsNullOrEmpty(target) ? "Save build" : "Save build [" + target + "]";
            if (message.Value<bool?>("deferred") == true) prefix += " deferred";
            CrucibleOutput.Write(prefix + ": " + (status ??
                (message.Value<bool?>("success") == true ? "succeeded." : "failed.")));
        }

        [JsonRpcMethod("cinnabar/log", UseSingleObjectParameterDeserialization = true)]
        public async Task ReceiveLogAsync(JObject message)
        {
            if (ActiveConnection == null) return;
            var text = message.Value<string>("message");
            var diagnostics = message.Value<string>("diagnostics");
            CrucibleOutput.Write(text);
            CrucibleOutput.WriteDiagnostics(diagnostics);
            await CrucibleOutput.ReplaceLiveErrorsAsync(diagnostics,
                message.Value<bool?>("failed") == true ? text : null);
        }

        internal static void Reset()
        {
            packets.Clear();
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                await CrucibleOutput.ClearLiveErrorsAsync();
                foreach (var item in listeners)
                {
                    if (item.Value.TryGetTarget(out var classifier)) classifier.Apply(null);
                    else listeners.TryRemove(item.Key, out _);
                }
            });
        }
    }

    [Export(typeof(IClassifierProvider)), ContentType("Cinnabar")]
    internal sealed class SemanticClassifierProvider : IClassifierProvider
    {
        [Import] internal ITextDocumentFactoryService Documents = null;
        [Import] internal IClassificationTypeRegistryService Types = null;

        public IClassifier GetClassifier(ITextBuffer buffer)
        {
            if (!Documents.TryGetTextDocument(buffer, out var document)) return null;
            return buffer.Properties.GetOrCreateSingletonProperty(() =>
                new SemanticClassifier(buffer, document.FilePath, Types));
        }
    }

    internal sealed class OutliningRegion
    {
        internal readonly SnapshotSpan Span;
        internal readonly string CollapsedForm;
        internal readonly bool IsImplementation;

        internal OutliningRegion(SnapshotSpan span, string collapsedForm, bool isImplementation = false)
        {
            Span = span;
            CollapsedForm = collapsedForm;
            IsImplementation = isImplementation;
        }
    }

    internal sealed class SemanticClassifier : IClassifier
    {
        private readonly ITextBuffer buffer;
        private readonly IClassificationTypeRegistryService types;
        private readonly object gate = new object();
        private ITextSnapshot snapshot;
        private ClassificationSpan[] spans = Array.Empty<ClassificationSpan>();
        private OutliningRegion[] outlines = Array.Empty<OutliningRegion>();
        public event EventHandler<ClassificationChangedEventArgs> ClassificationChanged;

        internal SemanticClassifier(ITextBuffer buffer, string path, IClassificationTypeRegistryService types)
        {
            this.buffer = buffer;
            this.types = types;
            // Do not display positions belonging to an older buffer snapshot.
            buffer.Changed += (_, e) => Translate(e);
            SemanticNotifications.Register(path, this);
        }

        private void Translate(TextContentChangedEventArgs edit)
        {
            var current = edit.After;
            lock (gate)
            {
                var kept = new List<ClassificationSpan>(spans.Length);
                foreach (var old in spans)
                {
                    // Insertion at a token boundary can merge two tokens. Do
                    // not reuse that token merely because its old text survives.
                    bool touched = false;
                    if (old.Span.Snapshot == edit.Before)
                        foreach (var change in edit.Changes)
                            if (change.OldPosition <= old.Span.End.Position &&
                                change.OldEnd >= old.Span.Start.Position) { touched = true; break; }
                    if (touched) continue;
                    var next = old.Span.TranslateTo(current, SpanTrackingMode.EdgeExclusive);
                    if (next.Length != 0 && next.GetText() == old.Span.GetText())
                        kept.Add(new ClassificationSpan(next, old.ClassificationType));
                }
                snapshot = current;
                spans = kept.ToArray();
                var regions = new List<OutliningRegion>(outlines.Length);
                foreach (var old in outlines)
                {
                    // Preserve unaffected regions while the compiler checks
                    // the edited snapshot. Do not retain edited ranges merely
                    // because a brace or comment delimiter survived.
                    bool touched = false;
                    if (old.Span.Snapshot == edit.Before)
                        foreach (var change in edit.Changes)
                            if (change.OldPosition <= old.Span.End.Position &&
                                change.OldEnd >= old.Span.Start.Position) { touched = true; break; }
                    if (touched) continue;
                    var next = old.Span.TranslateTo(current, SpanTrackingMode.EdgeExclusive);
                    if (next.Length > 1 &&
                        current.GetLineNumberFromPosition(next.Start.Position) != current.GetLineNumberFromPosition(next.End.Position - 1))
                    {
                        // Retain the visual region, but an edit outside it can change
                        // its semantic role. Wait for a complete matching packet.
                        regions.Add(new OutliningRegion(next, old.CollapsedForm));
                    }
                }
                outlines = regions.ToArray();
            }
            ClassificationChanged?.Invoke(this, new ClassificationChangedEventArgs(new SnapshotSpan(current, 0, current.Length)));
        }

        private void Invalidate(ITextSnapshot current)
        {
            lock (gate)
            {
                snapshot = current;
                spans = Array.Empty<ClassificationSpan>();
                outlines = Array.Empty<OutliningRegion>();
            }
            ClassificationChanged?.Invoke(this, new ClassificationChangedEventArgs(new SnapshotSpan(current, 0, current.Length)));
        }

        private IClassificationType TypeFor(string token)
        {
            string classification;
            switch (token)
            {
                case "controlKeyword": classification = "cppControlKeyword"; break;
                case "function": classification = "cppFunction"; break;
                case "method": classification = "cppMemberFunction"; break;
                case "class": case "enum": case "type": classification = "cppType"; break;
                case "typeParameter": classification = "cppClassTemplate"; break;
                case "variable": classification = "cppLocalVariable"; break;
                case "parameter": classification = "cppParameter"; break;
                case "property": classification = "cppMemberField"; break;
                case "namespace": classification = "cppNamespace"; break;
                case "enumMember": classification = "cppEnumerator"; break;
                case "keyword": case "string": case "comment": case "operator": classification = token; break;
                case "number": classification = "number"; break;
                // Keep namespaces/ordinary identifiers in the user's default text color.
                default: classification = "identifier"; break;
            }
            return types.GetClassificationType(classification) ??
                types.GetClassificationType(token == "controlKeyword" ? "keyword" :
                    token == "class" || token == "type" || token == "enum" ? "class name" :
                    token == "function" || token == "method" ? "method name" : "identifier");
        }

        private static bool TryPosition(ITextSnapshot snapshot, int? line, int? character, out int position)
        {
            position = 0;
            if (!line.HasValue || line.Value < 0 || line.Value >= snapshot.LineCount)
                return false;
            var textLine = snapshot.GetLineFromLineNumber(line.Value);
            // The LSP default for omitted character positions is line-end.
            int column = character ?? textLine.Length;
            if (column < 0 || column > textLine.Length) return false;
            position = textLine.Start.Position + column;
            return true;
        }

        private static bool TryFoldingRange(ITextSnapshot snapshot, JToken range, bool complete, out OutliningRegion region)
        {
            region = null;
            if (!(range is JObject)) return false;
            if (!TryPosition(snapshot, range.Value<int?>("startLine"), range.Value<int?>("startCharacter"), out int start) ||
                !TryPosition(snapshot, range.Value<int?>("endLine"), range.Value<int?>("endCharacter"), out int end) ||
                end <= start || snapshot.GetLineNumberFromPosition(start) == snapshot.GetLineNumberFromPosition(end - 1))
                return false;

            string placeholder = "...";
            if (range.Value<string>("kind") == "comment")
                placeholder = end - start >= 2 && snapshot[start] == '/' && snapshot[start + 1] == '*'
                    ? "/*...*/" : "//...";
            else if (snapshot[start] == '{' && snapshot[end - 1] == '}')
                placeholder = "{...}";
            region = new OutliningRegion(new SnapshotSpan(snapshot, start, end - start),
                placeholder, complete && range.Value<bool?>("implementation") == true);
            return true;
        }

        internal void Apply(SemanticPacket packet)
        {
            var current = buffer.CurrentSnapshot;
            if (packet == null) { Invalidate(current); return; }
            if (SemanticPacket.Hash(current.GetText()) != packet.Fingerprint) return;

            var result = new List<ClassificationSpan>(packet.Data.Length / 5);
            var regions = new List<OutliningRegion>();
            var braces = new Stack<int>();
            int line = 0, column = 0;
            for (int i = 0; i < packet.Data.Length; i += 5)
            {
                int dl = packet.Data[i], dc = packet.Data[i + 1], length = packet.Data[i + 2], kind = packet.Data[i + 3];
                if (dl < 0 || dc < 0 || length <= 0 || kind < 0 || kind >= packet.Legend.Length) return;
                if (dl > current.LineCount - 1 - line) return;
                line += dl;
                if (dl != 0) column = 0;
                var textLine = current.GetLineFromLineNumber(line);
                if (dc > textLine.Length - column) return;
                column += dc;
                if (length > textLine.Length - column) return;
                // Older compiler builds do not supply FoldingRanges. Retain
                // the prior brace-only fallback based on actual lexer tokens.
                int position = textLine.Start.Position + column;
                if (packet.FoldingRanges == null && packet.Legend[kind] == "operator" && length == 1)
                {
                    if (current[position] == '{')
                    {
                        braces.Push(position);
                    }
                    else if (current[position] == '}' && braces.Count != 0)
                    {
                        int start = braces.Pop();
                        if (current.GetLineNumberFromPosition(start) != line)
                        {
                            // Include both brace characters and the intervening
                            // newlines. The closing brace cannot remain on its own line.
                            regions.Add(new OutliningRegion(new SnapshotSpan(current, start, position - start + 1), "{...}"));
                        }
                    }
                }
                var type = TypeFor(packet.Legend[kind]);
                if (type != null)
                    result.Add(new ClassificationSpan(new SnapshotSpan(current, textLine.Start.Position + column, length), type));
            }
            if (packet.FoldingRanges != null)
            {
                foreach (var range in packet.FoldingRanges)
                {
                    try
                    {
                        if (TryFoldingRange(current, range, packet.Complete, out var region))
                            regions.Add(region);
                    }
                    catch (Exception ex) when (ex is FormatException || ex is OverflowException ||
                        ex is InvalidCastException || ex is ArgumentException ||
                        ex is Newtonsoft.Json.JsonException)
                    {
                        // Ignore a malformed optional region; classification
                        // remains available for the matching snapshot.
                    }
                }
            }
            lock (gate)
            {
                if (current != buffer.CurrentSnapshot) return;
                if (!packet.Complete && snapshot == current)
                {
                    // Incomplete parses may omit semantic occurrences entirely.
                    // Keep unchanged provisional spans unless new lexical or
                    // semantic data covers them. Navigation never uses these.
                    int index = 0;
                    var retained = new List<ClassificationSpan>();
                    foreach (var old in spans)
                    {
                        while (index < result.Count && result[index].Span.End <= old.Span.Start) ++index;
                        if (index == result.Count || result[index].Span.Start >= old.Span.End)
                            retained.Add(old);
                    }
                    result.AddRange(retained);
                    result.Sort((a, b) => a.Span.Start.Position.CompareTo(b.Span.Start.Position));
                }
                snapshot = current;
                spans = result.ToArray();
                regions.Sort((a, b) =>
                {
                    int start = a.Span.Start.Position.CompareTo(b.Span.Start.Position);
                    return start != 0 ? start : b.Span.Length.CompareTo(a.Span.Length);
                });
                outlines = regions.ToArray();
            }
            ClassificationChanged?.Invoke(this, new ClassificationChangedEventArgs(new SnapshotSpan(current, 0, current.Length)));
        }

        internal OutliningRegion[] GetOutliningRegions(ITextSnapshot requested)
        {
            lock (gate)
            {
                return snapshot == requested ? outlines : Array.Empty<OutliningRegion>();
            }
        }

        public IList<ClassificationSpan> GetClassificationSpans(SnapshotSpan span)
        {
            lock (gate)
            {
                var result = new List<ClassificationSpan>();
                if (snapshot != span.Snapshot) return result;
                int low = 0, high = spans.Length;
                while (low < high)
                {
                    int mid = low + (high - low) / 2;
                    if (spans[mid].Span.End <= span.Start) low = mid + 1;
                    else high = mid;
                }
                for (int i = low; i < spans.Length && spans[i].Span.Start < span.End; ++i)
                    if (spans[i].Span.IntersectsWith(span)) result.Add(spans[i]);
                return result;
            }
        }
    }
}
