using System;
using Cinnabar.Tools;

internal static class EditorActivationPolicyTests
{
    private static void Require(bool expected, bool actual, string name)
    {
        if (expected != actual) throw new InvalidOperationException(name);
    }
    private static int Main()
    {
        Require(true, CinnabarEditorActivationPolicy.ShouldRepair("src/main.cb", "text", false), "plain Cinnabar source");
        Require(true, CinnabarEditorActivationPolicy.ShouldRepair("src/SDK.CBI", "Plain Text", false), "case-insensitive interface");
        Require(true, CinnabarEditorActivationPolicy.ShouldRepair("src/main.CB", "code", false), "generic code editor");
        Require(false, CinnabarEditorActivationPolicy.ShouldRepair("src/main.cb", "Cinnabar", true), "existing language content type");
        Require(false, CinnabarEditorActivationPolicy.ShouldRepair("src/main.cbi", "CinnabarDerived", true), "derived language content type");
        Require(false, CinnabarEditorActivationPolicy.ShouldRepair("src/main.cb", "CSharp", false), "specialized editor preserved");
        Require(false, CinnabarEditorActivationPolicy.ShouldRepair("src/main.cb.bak", "text", false), "unrelated suffix");
        Require(false, CinnabarEditorActivationPolicy.ShouldRepair("src/main.cpp", "text", false), "foreign language");
        Require(false, CinnabarEditorActivationPolicy.ShouldRepair("src/readme.txt", "text", false), "text document");
        Require(false, CinnabarEditorActivationPolicy.ShouldRepair(null, "text", false), "no file identity");
        Console.WriteLine("PASS exact Cinnabar document content-type recovery and conservative exclusions");
        return 0;
    }
}
