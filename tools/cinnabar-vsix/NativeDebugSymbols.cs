using System;
using System.IO;
using System.Text;

namespace Cinnabar.Tools
{
    // The generation executable may have a different random basename from
    // its original linker's PDB. Read the actual PE CodeView receipt instead
    // of assuming Path.ChangeExtension(executable, ".pdb") is the symbol file.
    internal static class NativeDebugSymbols
    {
        internal static bool TryFind(string executable, out string pdb)
        {
            pdb = null;
            try
            {
                using (var stream = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(stream))
                {
                    bool Fits(long offset, long count) => offset >= 0 && count >= 0 && offset <= stream.Length && count <= stream.Length - offset;
                    if (!Fits(0, 64) || reader.ReadUInt16() != 0x5a4d) return false;
                    stream.Position = 0x3c;
                    long pe = reader.ReadUInt32();
                    if (!Fits(pe, 24)) return false;
                    stream.Position = pe;
                    if (reader.ReadUInt32() != 0x00004550) return false;
                    reader.ReadUInt16();
                    int sections = reader.ReadUInt16();
                    stream.Position = pe + 20;
                    int optionalSize = reader.ReadUInt16();
                    long optional = pe + 24;
                    if (sections == 0 || sections > 96 || !Fits(optional, optionalSize) || optionalSize < 2) return false;
                    stream.Position = optional;
                    var magic = reader.ReadUInt16();
                    int directoryBase = magic == 0x20b ? 112 : magic == 0x10b ? 96 : 0;
                    if (directoryBase == 0 || optionalSize < directoryBase + 7 * 8) return false;
                    stream.Position = optional + directoryBase - 4;
                    if (reader.ReadUInt32() < 7) return false;
                    stream.Position = optional + directoryBase + 6 * 8;
                    long rva = reader.ReadUInt32(), bytes = reader.ReadUInt32();
                    if (rva == 0 || bytes < 28 || bytes > 28 * 256 || bytes % 28 != 0) return false;
                    long table = -1, sectionTable = optional + optionalSize;
                    if (!Fits(sectionTable, sections * 40L)) return false;
                    for (int i = 0; i < sections; ++i)
                    {
                        stream.Position = sectionTable + i * 40L + 12;
                        long virtualAddress = reader.ReadUInt32(), rawSize = reader.ReadUInt32(), rawPointer = reader.ReadUInt32();
                        long delta = rva - virtualAddress;
                        if (delta >= 0 && delta <= rawSize && bytes <= rawSize - delta && Fits(rawPointer + delta, bytes))
                        {
                            table = rawPointer + delta;
                            break;
                        }
                    }
                    if (table < 0) return false;
                    for (long offset = 0; offset < bytes; offset += 28)
                    {
                        stream.Position = table + offset + 12;
                        if (reader.ReadUInt32() != 2) continue; // IMAGE_DEBUG_TYPE_CODEVIEW
                        long size = reader.ReadUInt32();
                        reader.ReadUInt32();
                        long pointer = reader.ReadUInt32();
                        if (size < 25 || size > 32768 || !Fits(pointer, size)) continue;
                        stream.Position = pointer;
                        if (reader.ReadUInt32() != 0x53445352) continue; // RSDS
                        stream.Position = pointer + 24; // signature, GUID, age
                        var path = reader.ReadBytes((int)size - 24);
                        int end = Array.IndexOf(path, (byte)0);
                        if (end <= 0) continue;
                        var basename = Path.GetFileName(Encoding.UTF8.GetString(path, 0, end));
                        if (string.IsNullOrEmpty(basename) || !string.Equals(Path.GetExtension(basename), ".pdb", StringComparison.OrdinalIgnoreCase)) continue;
                        var candidate = Path.Combine(Path.GetDirectoryName(executable), basename);
                        if (!File.Exists(candidate) || (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0) continue;
                        pdb = candidate;
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is NotSupportedException ||
                ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { }
            return false;
        }
    }
}
