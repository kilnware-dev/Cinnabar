using System;
using System.IO;

namespace Cinnabar.Tools
{
    // Only the language's file extensions are eligible. An intentional
    // specialized editor association is not a generic plain-text fallback.
    internal static class CinnabarEditorActivationPolicy
    {
        internal static bool IsCinnabarDocument(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var extension = Path.GetExtension(path);
            return string.Equals(extension, ".cb", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".cbi", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool ShouldRepair(string path, string contentType, bool alreadyCinnabar)
        {
            if (!IsCinnabarDocument(path) || alreadyCinnabar) return false;
            switch ((contentType ?? "").ToLowerInvariant())
            {
                case "text": case "plaintext": case "plain text": case "code":
                case "remote": case "code-remote": case "unknown": return true;
                default: return false;
            }
        }
    }
}
