// Kate normalizes CRLF buffers to LF, while Crucible settles exact saved bytes.
// This bridge substitutes actual disk text only after strict line-ending
// equivalence with the current tracked editor document/version. No other
// content, whitespace, encoding or unsaved edit is treated as saved.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

internal sealed class KateWindowsDocuments
{
    private sealed class Document
    {
        internal int Version;
        internal string Uri,Language,Editor,Forwarded;
    }
    private readonly Dictionary<string,Document> documents=new Dictionary<string,Document>(StringComparer.Ordinal);
    private readonly HashSet<string> uncertain=new HashSet<string>(StringComparer.Ordinal);
    private bool unknownDocumentEvent;
    // Called with the mux writer lock, immediately before the daemon request.
    // This is an extra conservative check, never a substitute for the
    // compiler's current-source / dirty-overlay fence.
    internal void RequireSaved()
    {
        if(unknownDocumentEvent || uncertain.Count!=0)
            throw new IOException("Save and reopen the Cinnabar document (editor change tracking was uncertain) before Run.");
        foreach(var document in documents.Values)
        {
            var disk=EquivalentSaved(document.Uri,document.Editor);
            if(disk==null || disk!=document.Forwarded)
                throw new IOException("Save the workspace before Run.");
        }
    }
    private static Dictionary<string,object> Map(Dictionary<string,object> parent,string key)
    {
        object value;
        if(!parent.TryGetValue(key,out value) || !(value is Dictionary<string,object>))throw new InvalidDataException("Invalid document notification");
        return (Dictionary<string,object>)value;
    }
    private static string Text(Dictionary<string,object> value,string key)
    {
        var text=CinnabarKateWindows.Text(value,key);
        if(text==null)throw new InvalidDataException("Missing document text or URI");
        return text;
    }
    private static int Number(Dictionary<string,object> value,string key)
    {
        object item;
        if(!value.TryGetValue(key,out item) || !(item is int))throw new InvalidDataException("Invalid LSP position/version");
        return (int)item;
    }
    private static string CanonicalNewlines(string text) {return text.Replace("\r\n","\n");}
    private static string EquivalentSaved(string uri,string editor)
    {
        try
        {
            var path=CinnabarKateWindows.LocalUri(uri);
            if(!CinnabarKateWindows.IsLocalAbsolute(path) || !File.Exists(path) || new FileInfo(path).Length>64*1024*1024)return null;
            var disk=new UTF8Encoding(false,true).GetString(File.ReadAllBytes(path));
            return disk==editor || CanonicalNewlines(disk)==CanonicalNewlines(editor)?disk:null;
        }
        catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
        catch(DecoderFallbackException){return null;}
        catch(ArgumentException){return null;}
    }
    private static int Offset(string text,Dictionary<string,object> position)
    {
        int line=Number(position,"line"),character=Number(position,"character"),begin=0;
        if(line<0 || character<0)throw new InvalidDataException("Invalid LSP position");
        for(int i=0;i<line;++i){int found=text.IndexOf('\n',begin);if(found<0)throw new InvalidDataException("LSP line outside document");begin=found+1;}
        int end=text.IndexOf('\n',begin);
        if(end<0)end=text.Length;
        else if(end>begin && text[end-1]=='\r')--end;
        if(character>end-begin)throw new InvalidDataException("LSP character outside line");
        int offset=begin+character;
        if(offset>0 && offset<text.Length && Char.IsHighSurrogate(text[offset-1]) && Char.IsLowSurrogate(text[offset]))
            throw new InvalidDataException("LSP edit splits a UTF-16 surrogate pair");
        return offset;
    }
    private static string Apply(string text,object changes)
    {
        var items=changes as object[];if(items==null)throw new InvalidDataException("Invalid LSP edit array");
        foreach(var item in items)
        {
            var change=item as Dictionary<string,object>;if(change==null)throw new InvalidDataException("Invalid LSP edit");
            var replacement=Text(change,"text");
            if(!change.ContainsKey("range")){text=replacement;continue;}
            var range=Map(change,"range");int begin=Offset(text,Map(range,"start")),end=Offset(text,Map(range,"end"));
            if(begin>end)throw new InvalidDataException("Invalid LSP edit range");
            text=text.Substring(0,begin)+replacement+text.Substring(end);
        }
        return text;
    }
    private static Dictionary<string,object> Notification(string method,Dictionary<string,object> parameters)
    {return WindowsLspMux.Object("jsonrpc","2.0","method",method,"params",parameters);}

    internal byte[][] Prepare(byte[] original,Dictionary<string,object> message)
    {
        var method=CinnabarKateWindows.Text(message,"method");
        if(method!="textDocument/didOpen" && method!="textDocument/didChange" && method!="textDocument/didSave" && method!="textDocument/didClose")return new[]{original};
        string uri=null;
        try
        {
            var parameters=Map(message,"params");var descriptor=Map(parameters,"textDocument");uri=Text(descriptor,"uri");
            if(method=="textDocument/didClose"){documents.Remove(uri);uncertain.Remove(uri);return new[]{original};}
            if(method=="textDocument/didOpen")
            {
                var editor=Text(descriptor,"text");var saved=EquivalentSaved(uri,editor);var forwarded=saved??editor;
                var document=new Document{Uri=uri,Language=Text(descriptor,"languageId"),Version=Number(descriptor,"version"),Editor=editor,Forwarded=forwarded};
                documents[uri]=document;uncertain.Remove(uri);
                if(forwarded==editor)return new[]{original};
                descriptor["text"]=forwarded;return new[]{WindowsLspMux.Frame(message)};
            }
            Document current;if(!documents.TryGetValue(uri,out current)){uncertain.Add(uri);return new[]{original};}
            if(method=="textDocument/didChange")
            {
                int version=Number(descriptor,"version");if(version<=current.Version)return new[]{original};
                object changes;if(!parameters.TryGetValue("contentChanges",out changes))throw new InvalidDataException("Missing LSP changes");
                current.Editor=Apply(current.Editor,changes);current.Version=version;
                // Full-text replacement avoids applying editor UTF-16 ranges
                // to an overlay whose CRLF encoding differs from the buffer.
                current.Forwarded=EquivalentSaved(uri,current.Editor)??current.Editor;
                parameters["contentChanges"]=new object[]{WindowsLspMux.Object("text",current.Forwarded)};
                return new[]{WindowsLspMux.Frame(message)};
            }
            object supplied;
            if(parameters.TryGetValue("text",out supplied) && (!(supplied is string) || CanonicalNewlines((string)supplied)!=CanonicalNewlines(current.Editor)))
            { uncertain.Add(uri);return new[]{original}; }
            var savedText=EquivalentSaved(uri,current.Editor);
            if(savedText==null || savedText==current.Forwarded)return new[]{original};
            // Crucible's didSave schedules disk builds but does not replace
            // overlay text; didChange requires a strictly greater version.
            // Close/open only this already-saved equivalent document at the
            // actual editor version, then forward its real save. The mux sends
            // this group atomically relative to private Run requests.
            var close=Notification("textDocument/didClose",WindowsLspMux.Object("textDocument",WindowsLspMux.Object("uri",uri)));
            var open=Notification("textDocument/didOpen",WindowsLspMux.Object("textDocument",WindowsLspMux.Object("uri",uri,"languageId",current.Language,"version",current.Version,"text",savedText)));
            current.Forwarded=savedText;
            return new[]{WindowsLspMux.Frame(close),WindowsLspMux.Frame(open),original};
        }
        catch(Exception error)
        {
            if(!(error is IOException || error is ArgumentException || error is DecoderFallbackException || error is InvalidDataException))throw;
            if(uri!=null){documents.Remove(uri);uncertain.Add(uri);}else unknownDocumentEvent=true;
            // Unknown edit state means no saved-byte substitution; the daemon
            // retains its own exact dirty check. No invented clean overlay.
            CinnabarKateWindows.Log("Cinnabar Kate document tracking: "+error.Message);
            return new[]{original};
        }
    }
}
