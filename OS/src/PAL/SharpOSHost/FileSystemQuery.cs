using System.Runtime;
using OS.Hal;

namespace OS.PAL.SharpOSHost
{
    // step 99 pass 7 / step126.20 — FS query exports. PAL Win32 FS getters
    // (GetFileAttributesW, GetFileAttributesExW, FindFirstFileW,
    // NtQueryDirectoryFile) forward through these. Probe-the-FAT logic stays
    // kernel-side per CLAUDE.md invariant (logic-in-kernel).
    //
    // Paths arrive wide, as the BCL gave them ("C:\x", "\\?\C:\x"), and go
    // through one normalizer, HostedFiles.FatPath (step258). C:\ is the root
    // of the FAT volume. Once it is mounted, attributes, sizes and times are
    // what the volume says (step258). Before, from the UEFI bridge:
    //   • drive root                                     → directory
    //   • "\sharpos" (canonical root)                    → directory
    //   • path ending in a file extension                → probe TryStat
    //   • any other path starting with "\sharpos\…"      → assume directory
    //
    // FindFirstFileW's pattern (name, '*', '?') is matched here, not in the
    // PAL; the PAL keeps the pattern and a cursor (step258).
    internal static unsafe class FileSystemQuery
    {
        public const uint AttrInvalid   = 0xFFFFFFFFu;   // Win32 INVALID_FILE_ATTRIBUTES
        public const uint AttrNormal    = 0x00000080u;   // FILE_ATTRIBUTE_NORMAL
        public const uint AttrDirectory = 0x00000010u;   // FILE_ATTRIBUTE_DIRECTORY

        /// <summary>
        /// GetFileAttributes(Ex)W: attributes, size and last write time
        /// (FILETIME, 0 when there is none) of a path; AttrInvalid when
        /// nothing is there. Once the FAT volume is mounted this is what the
        /// volume says (step258) — before, every extensionless path under
        /// \sharpos was "a directory", so Test-Path and mkdir believed in
        /// directories that were not there.
        /// </summary>
        [RuntimeExport("SharpOSHost_GetFileInfo")]
        public static uint GetFileInfo(char* path, ulong* size, long* writeTime)
        {
            if (size != null) *size = 0;
            if (writeTime != null) *writeTime = 0;
            string p = HostedFiles.FatPath(path);
            if (p == null) return AttrInvalid;

            // Drive root — also bare "C:", which PowerShell asks for while it
            // mounts the C: drive — and "." are directories.
            if (IsRoot(p) || p == ".") return AttrDirectory;

            if (Fat32.Mounted)
            {
                if (!Fat32.StatEntry(p, out uint bytes, out bool isDir, out uint written))
                    return AttrInvalid;
                if (size != null) *size = isDir ? 0 : bytes;
                if (writeTime != null) *writeTime = HostedFiles.FileTimeOf(written);
                return isDir ? AttrDirectory : AttrNormal;
            }

            return PreMountAttributes(p);
        }

        private static bool IsRoot(string p)
            => p.Length == 0 || (p.Length == 1 && (p[0] == '\\' || p[0] == '/'));

        // Before the FAT volume is mounted the UEFI bridge only knows "a file
        // is there or not": \sharpos and what lies under it are assumed
        // directories unless the name has an extension.
        private static uint PreMountAttributes(string p)
        {
            bool underSharpOS = p.Length >= 8 && (p[0] == '\\' || p[0] == '/')
                && string.Compare(p, 1, "sharpos", 0, 7, System.StringComparison.OrdinalIgnoreCase) == 0
                && (p.Length == 8 || p[8] == '\\' || p[8] == '/');
            if (!underSharpOS) return AttrInvalid;
            if (p.Length == 8) return AttrDirectory;

            // Path with file extension → cheap Stat probe (no content
            // read). PS hits this hundreds of times per assembly load —
            // historic TryReadFile path slurped whole DLLs into
            // NativeArena and OOM'd the box.
            if (HasFileExtension(p))
            {
                if (!Platform.TryStat(p, out _, out bool isDir))
                    return AttrInvalid;
                return isDir ? AttrDirectory : AttrNormal;
            }

            return AttrDirectory;
        }

        private static bool HasFileExtension(string p)
        {
            // Look back from end for the last '.' before any separator.
            int len = p.Length;
            for (int i = len - 1; i >= 0 && i > len - 16; i--)
            {
                char c = p[i];
                if (c == '\\' || c == '/') return false;
                if (c == '.') return i < len - 1;   // at least one char after '.'
            }
            return false;
        }

        // SharpOSHost_FindDirEntry — single-entry directory enumeration for
        // NtQueryDirectoryFile (the BCL's FileSystemEnumerator). The caller
        // tracks the index; we hand back one entry at a time. Returns name
        // length (0 = no more entries / not a dir), writes name into outName
        // (max outNameChars, sans NUL), and Win32-style attribute bits via
        // outAttrs.
        [RuntimeExport("SharpOSHost_FindDirEntry")]
        public static uint FindDirEntry(char* path, uint index,
                                         char* outName, uint outNameChars,
                                         uint* outAttrs, uint* outSize, long* outWriteTime)
        {
            if (outAttrs != null) *outAttrs = 0;
            if (outSize != null) *outSize = 0;
            if (outWriteTime != null) *outWriteTime = 0;
            if (path == null || outName == null || outNameChars == 0) return 0;
            return EntryAt(HostedFiles.FatPath(path), index,
                           outName, outNameChars, outAttrs, outSize, outWriteTime);
        }

        /// <summary>
        /// FindFirstFileW / FindNextFileW: the entries of a search pattern
        /// ("C:\dir\*", "\\?\C:\dir\*.txt", or a bare "C:\dir\name" — the entry
        /// itself, which Directory.Delete(recursive) asks for before it
        /// descends). <paramref name="cursor"/> is the caller's position, 0 to
        /// start; it is moved past the entry returned. Returns the name length,
        /// 0 when there is no (further) match. '*' and '?' as in Win32; case
        /// is folded for ASCII only.
        /// </summary>
        [RuntimeExport("SharpOSHost_FindFileEntry")]
        public static uint FindFileEntry(char* pattern, uint* cursor,
                                         char* outName, uint outNameChars,
                                         uint* outAttrs, uint* outSize, long* outWriteTime)
        {
            if (outAttrs != null) *outAttrs = 0;
            if (outSize != null) *outSize = 0;
            if (outWriteTime != null) *outWriteTime = 0;
            if (pattern == null || cursor == null || outName == null || outNameChars == 0) return 0;

            string full = HostedFiles.FatPath(pattern);
            int sep = full.Length - 1;
            while (sep >= 0 && full[sep] != '\\' && full[sep] != '/') sep--;
            string dir = sep <= 0 ? "\\" : full.Substring(0, sep);
            string name = full.Substring(sep + 1);
            if (name.Length == 0) return 0;

            if (name.IndexOf('*') < 0 && name.IndexOf('?') < 0)
            {
                if (*cursor != 0 || name.Length > (int)outNameChars) return 0;
                uint bytes, written = 0;
                bool isDir;
                if (Fat32.Mounted ? !Fat32.StatEntry(full, out bytes, out isDir, out written)
                                  : !Platform.TryStat(full, out bytes, out isDir))
                    return 0;
                *cursor = 1;
                for (int i = 0; i < name.Length; i++) outName[i] = name[i];
                if (outAttrs != null) *outAttrs = isDir ? AttrDirectory : AttrNormal;
                if (outSize != null) *outSize = isDir ? 0 : bytes;
                if (outWriteTime != null && Fat32.Mounted) *outWriteTime = HostedFiles.FileTimeOf(written);
                return (uint)name.Length;
            }

            bool all = name == "*" || name == "*.*";
            while (true)
            {
                uint n = EntryAt(dir, *cursor, outName, outNameChars, outAttrs, outSize, outWriteTime);
                if (n == 0) return 0;
                *cursor = *cursor + 1;
                if (all || WildcardMatch(name, outName, (int)n)) return n;
            }
        }

        private static char FoldAscii(char c) => c >= 'A' && c <= 'Z' ? (char)(c + 32) : c;

        // '*' — any run, '?' — one character; backtracks to the last '*'.
        private static bool WildcardMatch(string pattern, char* name, int nameLen)
        {
            int p = 0, n = 0, star = -1, mark = 0;
            while (n < nameLen)
            {
                if (p < pattern.Length && (pattern[p] == '?' || FoldAscii(pattern[p]) == FoldAscii(name[n])))
                {
                    p++; n++;
                }
                else if (p < pattern.Length && pattern[p] == '*')
                {
                    star = p++;
                    mark = n;
                }
                else if (star >= 0)
                {
                    p = star + 1;
                    n = ++mark;
                }
                else return false;
            }
            while (p < pattern.Length && pattern[p] == '*') p++;
            return p == pattern.Length;
        }

        // One entry of a directory by index (FAT order, "." and ".." included
        // as the volume keeps them).
        private static uint EntryAt(string path, uint index,
                                    char* outName, uint outNameChars,
                                    uint* outAttrs, uint* outSize, long* outWriteTime)
        {
            // Drive root before the volume is mounted — "\sharpos" as the
            // sole entry. Mounted, the root is listed as it is.
            bool root = IsRoot(path);
            if (root && !Fat32.Mounted)
            {
                if (index != 0) return 0;
                if (outNameChars < 7) return 0;
                outName[0] = 's'; outName[1] = 'h'; outName[2] = 'a';
                outName[3] = 'r'; outName[4] = 'p'; outName[5] = 'o'; outName[6] = 's';
                if (outAttrs != null) *outAttrs = AttrDirectory;
                return 7;
            }

            if (root) path = "\\";

            if (!Platform.TryReadDirectoryEntry(path, index, outName, outNameChars,
                                                out uint nameLen, out ulong attrs))
                return 0;

            // Map FAT attrs (low bit 0x10 = dir) to Win32; default to normal
            // file if no dir bit set. Size is packed in upper 32 bits of attrs
            // (Fat32.EnumDir convention) — extract for outSize.
            uint w32 = (uint)(attrs & 0x10UL);
            if (outAttrs != null) *outAttrs = w32 != 0 ? AttrDirectory : AttrNormal;
            if (outSize != null) *outSize = (uint)(attrs >> 32);

            // The entry's time (step258): Get-ChildItem's LastWriteTime, which
            // was 1601 for every file. EnumDir gives no time; the entry's own
            // stat does.
            if (outWriteTime != null && Fat32.Mounted)
            {
                char last = path[path.Length - 1];
                string full = (last == '\\' || last == '/' ? path : path + "\\")
                            + System.String.FromUtf16(outName, (int)nameLen);
                if (Fat32.StatEntry(full, out _, out _, out uint written))
                    *outWriteTime = HostedFiles.FileTimeOf(written);
            }
            return nameLen;
        }
    }
}
