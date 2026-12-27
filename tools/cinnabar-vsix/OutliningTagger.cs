using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace Cinnabar.Tools
{
    [Export(typeof(ITaggerProvider))]
    [ContentType("Cinnabar")]
    [TagType(typeof(IOutliningRegionTag))]
    internal sealed class OutliningTaggerProvider : ITaggerProvider
    {
        [Import] internal ITextDocumentFactoryService Documents = null;
        [Import] internal IClassificationTypeRegistryService Types = null;

        public ITagger<T> CreateTagger<T>(ITextBuffer buffer) where T : ITag
        {
            if (!Documents.TryGetTextDocument(buffer, out var document))
            {
                return null;
            }

            var classifier = buffer.Properties.GetOrCreateSingletonProperty(() =>
                new SemanticClassifier(buffer, document.FilePath, Types));
            return buffer.Properties.GetOrCreateSingletonProperty(() =>
                new OutliningTagger(classifier)) as ITagger<T>;
        }
    }

    internal sealed class OutliningTagger : ITagger<IOutliningRegionTag>
    {
        private readonly SemanticClassifier classifier;

        internal OutliningTagger(SemanticClassifier classifier)
        {
            this.classifier = classifier;
            classifier.ClassificationChanged += OnClassificationChanged;
        }

        public event EventHandler<SnapshotSpanEventArgs> TagsChanged;

        private void OnClassificationChanged(object sender, ClassificationChangedEventArgs args)
        {
            TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(args.ChangeSpan));
        }

        public IEnumerable<ITagSpan<IOutliningRegionTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (spans.Count == 0)
            {
                yield break;
            }

            foreach (var region in classifier.GetOutliningRegions(spans[0].Snapshot))
            {
                foreach (var requested in spans)
                {
                    if (!region.Span.IntersectsWith(requested))
                    {
                        continue;
                    }
                    // VS owns the outline state and its standard Collapse All,
                    // Expand All and Collapse to Definitions commands.
                    yield return new TagSpan<IOutliningRegionTag>(region.Span,
                        new OutliningRegionTag(false, region.IsImplementation,
                            region.CollapsedForm, region.Span.GetText()));
                    break;
                }
            }
        }
    }
}
