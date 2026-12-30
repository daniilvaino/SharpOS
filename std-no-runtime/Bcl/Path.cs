// System.IO.Path — BCL-compat slice with the Unix behaviour (step215).
//
// Written after dotnet/runtime System.Private.CoreLib Path.cs + Path.Unix.cs
// (GetDirectoryNameOffset, GetFullPathInternal, RemoveRelativeSegments), not
// a file-for-file port. Cuts:
//   - No GetRelativePath. Exists and GetTempFileName ask the file system, so
//     they are the app tier's (sdk/Path.AppHost.cs). GetRandomFileName is
//     ported as is (Lua-CSharp's io.tmpfile).
//   - Span overloads only for GetFileName and GetDirectoryName; Join,
//     TrimEndingDirectorySeparator, EndsInDirectorySeparator, GetTempPath —
//     release 0.1, for the archive ports.
//
// SharpOS path model: one rooted namespace, '/' separator, ';' between the
// entries of PATH — as the hosted runtime has it, not Unix's ':' (step215). Absolute = starts with '/'. Relative = taken from the
// process's working directory. The hosted runtime keeps its Windows model
// (OS/src/PAL/SharpOSHost/WindowsPath.cs).

namespace System.IO
{
    public static partial class Path
    {
        public const char DirectorySeparatorChar = '/';
        public const char AltDirectorySeparatorChar = '/';
        public const char VolumeSeparatorChar = '/';
        public const char PathSeparator = ';';

        // Unix's (BCL Path.Unix.cs): only NUL is invalid in a name, and '/'
        // as well in a file name.
        public static char[] GetInvalidFileNameChars() => new char[] { '\0', '/' };

        public static char[] GetInvalidPathChars() => new char[] { '\0' };

        public static string? GetPathRoot(string? path)
        {
            if (path == null || path.Length == 0) return null;
            return IsPathRooted(path) ? "/" : string.Empty;
        }

        public static ReadOnlySpan<char> GetPathRoot(ReadOnlySpan<char> path) =>
            path.Length > 0 && path[0] == DirectorySeparatorChar ? "/".AsSpan() : ReadOnlySpan<char>.Empty;

        public static bool IsPathRooted(string? path)
            => path != null && path.Length > 0 && path[0] == DirectorySeparatorChar;

        public static bool IsPathFullyQualified(string? path)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            return IsPathRooted(path);
        }

        public static string GetFullPath(string path)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (path.Length == 0) throw new ArgumentException("The value cannot be an empty string.", nameof(path));
            if (path.IndexOf('\0') >= 0) throw new ArgumentException("Illegal characters in path.", nameof(path));
            return GetFullPathInternal(path);
        }

        public static string GetFullPath(string path, string basePath)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (basePath == null) throw new ArgumentNullException(nameof(basePath));
            if (!IsPathFullyQualified(basePath)) throw new ArgumentException("Basepath argument is not fully qualified.", nameof(basePath));
            if (basePath.IndexOf('\0') >= 0 || path.IndexOf('\0') >= 0) throw new ArgumentException("Illegal characters in path.");

            if (IsPathFullyQualified(path)) return GetFullPathInternal(path);
            return GetFullPathInternal(Combine(basePath, path));
        }

        private static string GetFullPathInternal(string path)
        {
            if (!IsPathRooted(path))
                path = Combine(Environment.CurrentDirectory, path);

            string collapsed = RemoveRelativeSegments(path);
            return collapsed.Length == 0 ? "/" : collapsed;
        }

        // BCL PathInternal.RemoveRelativeSegments for a rooted Unix path:
        // "." dropped, ".." takes the segment before it (never the root),
        // repeated separators collapsed; a trailing separator stays.
        private static string RemoveRelativeSegments(string path)
        {
            var sb = new System.Text.StringBuilder(path.Length);
            sb.Append('/');
            int i = 1;
            while (i < path.Length)
            {
                char c = path[i];
                if (c == '/')
                {
                    if (sb[sb.Length - 1] != '/') sb.Append('/');
                    i++;
                    continue;
                }

                int end = i;
                while (end < path.Length && path[end] != '/') end++;
                int length = end - i;

                if (length == 1 && c == '.')
                {
                    i = end + 1;
                    continue;
                }
                if (length == 2 && c == '.' && path[i + 1] == '.')
                {
                    // Back over the separator ending the previous segment, then the segment.
                    int keep = sb.Length - 1;
                    while (keep > 0 && sb[keep - 1] != '/') keep--;
                    if (keep < 1) keep = 1;
                    sb.Length = keep;
                    i = end + 1;
                    continue;
                }

                sb.Append(path, i, length);
                if (end < path.Length) sb.Append('/');
                i = end + 1;
            }
            return sb.ToString();
        }

        // BCL HasExtension: a '.' in the file name that is not its last character.
        public static bool HasExtension(string? path)
        {
            if (path == null) return false;
            for (int i = path.Length - 1; i >= 0; i--)
            {
                char c = path[i];
                if (c == '.') return i != path.Length - 1;
                if (c == DirectorySeparatorChar) break;
            }
            return false;
        }

        public static string Combine(string path1, string path2)
        {
            if (path1 == null) throw new ArgumentNullException(nameof(path1));
            if (path2 == null) throw new ArgumentNullException(nameof(path2));
            if (path2.Length == 0) return path1;
            if (path1.Length == 0 || IsPathRooted(path2)) return path2;
            return path1[path1.Length - 1] == DirectorySeparatorChar
                ? path1 + path2
                : path1 + DirectorySeparatorChar + path2;
        }

        public static string Combine(string path1, string path2, string path3)
            => Combine(Combine(path1, path2), path3);

        public static string Combine(string path1, string path2, string path3, string path4)
            => Combine(Combine(Combine(path1, path2), path3), path4);

        public static string? GetFileName(string? path)
        {
            if (path == null) return null;
            int i = path.LastIndexOf(DirectorySeparatorChar);
            return i < 0 ? path : path.Substring(i + 1);
        }

        // BCL GetDirectoryName: null for a root or an empty path; separators
        // before the file name trimmed, but never the root's.
        public static string? GetDirectoryName(string? path)
        {
            if (path == null || path.Length == 0) return null;
            int rootLength = IsPathRooted(path) ? 1 : 0;
            int end = path.Length;
            if (end <= rootLength) return null;

            while (end > rootLength && path[--end] != DirectorySeparatorChar) ;
            while (end > rootLength && path[end - 1] == DirectorySeparatorChar) end--;
            return CollapseSeparators(path.Substring(0, end));
        }

        // BCL PathInternal.NormalizeDirectorySeparators on Unix: runs of '/' become one.
        private static string CollapseSeparators(string path)
        {
            if (path.IndexOf("//", StringComparison.Ordinal) < 0) return path;
            var sb = new System.Text.StringBuilder(path.Length);
            for (int i = 0; i < path.Length; i++)
            {
                if (path[i] == DirectorySeparatorChar && i > 0 && path[i - 1] == DirectorySeparatorChar) continue;
                sb.Append(path[i]);
            }
            return sb.ToString();
        }

        public static ReadOnlySpan<char> GetFileName(ReadOnlySpan<char> path)
        {
            int i = path.LastIndexOf(DirectorySeparatorChar);
            return i < 0 ? path : path.Slice(i + 1);
        }

        // BCL's span overload: as the string one, without collapsing separators.
        public static ReadOnlySpan<char> GetDirectoryName(ReadOnlySpan<char> path)
        {
            if (path.IsEmpty) return ReadOnlySpan<char>.Empty;
            int rootLength = path[0] == DirectorySeparatorChar ? 1 : 0;
            int end = path.Length;
            if (end <= rootLength) return ReadOnlySpan<char>.Empty;
            while (end > rootLength && path[--end] != DirectorySeparatorChar) ;
            while (end > rootLength && path[end - 1] == DirectorySeparatorChar) end--;
            return path.Slice(0, end);
        }

        // Join: no rooting rules, unlike Combine — a separator between the
        // parts when neither has one at the seam (BCL Path.Join).
        public static string Join(ReadOnlySpan<char> path1, ReadOnlySpan<char> path2)
        {
            if (path1.Length == 0) return path2.ToString();
            if (path2.Length == 0) return path1.ToString();
            bool separated = path1[path1.Length - 1] == DirectorySeparatorChar || path2[0] == DirectorySeparatorChar;
            return separated ? string.Concat(path1, path2) : string.Concat(path1, DirectorySeparatorCharAsSpan, path2);
        }

        public static string Join(ReadOnlySpan<char> path1, ReadOnlySpan<char> path2, ReadOnlySpan<char> path3)
            => Join(Join(path1, path2).AsSpan(), path3);

        public static string Join(string? path1, string? path2) => Join(path1.AsSpan(), path2.AsSpan());

        public static string Join(string? path1, string? path2, string? path3) => Join(path1.AsSpan(), path2.AsSpan(), path3.AsSpan());

        private static ReadOnlySpan<char> DirectorySeparatorCharAsSpan => "/";

        public static string TrimEndingDirectorySeparator(string path) => PathInternal.TrimEndingDirectorySeparator(path);

        public static ReadOnlySpan<char> TrimEndingDirectorySeparator(ReadOnlySpan<char> path) => PathInternal.TrimEndingDirectorySeparator(path);

        public static bool EndsInDirectorySeparator(string? path) => PathInternal.EndsInDirectorySeparator(path);

        public static bool EndsInDirectorySeparator(ReadOnlySpan<char> path) => PathInternal.EndsInDirectorySeparator(path);

        /// <summary>BCL's on Unix: TMPDIR, or /tmp/, with a separator at the end. Nothing is created.</summary>
        public static string GetTempPath()
        {
            string? tmp = Environment.GetEnvironmentVariable("TMPDIR");
            if (string.IsNullOrEmpty(tmp)) return "/tmp/";
            return PathInternal.EnsureTrailingSeparator(tmp);
        }

        // GetRandomFileName and Populate83FileNameFromRandomBytes: ported from
        // dotnet/runtime Path.cs (.NET 10, the fork), bodies verbatim.
        // SharpOS cut: Interop.GetRandomBytes → RandomNumberGenerator.Fill, the
        // source both tiers share (RDRAND through SystemRandom).
        private const int KeyLength = 8;

        /// <summary>
        /// Returns a cryptographically strong random 8.3 string that can be
        /// used as either a folder name or a file name.
        /// </summary>
        public static unsafe string GetRandomFileName()
        {
            byte* pKey = stackalloc byte[KeyLength];
            System.Security.Cryptography.RandomNumberGenerator.Fill(new Span<byte>(pKey, KeyLength)); // SharpOS cut: Interop.GetRandomBytes

            return string.Create(
                    12, (IntPtr)pKey, (span, key) => // 12 == 8 + 1 (for period) + 3
                         Populate83FileNameFromRandomBytes((byte*)key, KeyLength, span));
        }

        private static ReadOnlySpan<byte> Base32Char => "abcdefghijklmnopqrstuvwxyz012345"u8;

        internal static unsafe void Populate83FileNameFromRandomBytes(byte* bytes, int byteCount, Span<char> chars)
        {
            // This method requires bytes of length 8 and chars of length 12.
            System.Diagnostics.Debug.Assert(bytes != null);
            System.Diagnostics.Debug.Assert(byteCount == 8, $"Unexpected {nameof(byteCount)}");
            System.Diagnostics.Debug.Assert(chars.Length == 12, $"Unexpected {nameof(chars)}.Length");

            byte b0 = bytes[0];
            byte b1 = bytes[1];
            byte b2 = bytes[2];
            byte b3 = bytes[3];
            byte b4 = bytes[4];

            // write to chars[11] first in order to eliminate redundant bounds checks
            chars[11] = (char)Base32Char[bytes[7] & 0x1F];

            // Consume the 5 Least significant bits of the first 5 bytes
            chars[0] = (char)Base32Char[b0 & 0x1F];
            chars[1] = (char)Base32Char[b1 & 0x1F];
            chars[2] = (char)Base32Char[b2 & 0x1F];
            chars[3] = (char)Base32Char[b3 & 0x1F];
            chars[4] = (char)Base32Char[b4 & 0x1F];

            // Consume 3 MSB of b0, b1, MSB bits 6, 7 of b3, b4
            chars[5] = (char)Base32Char[
                    ((b0 & 0xE0) >> 5) |
                    ((b3 & 0x60) >> 2)];

            chars[6] = (char)Base32Char[
                    ((b1 & 0xE0) >> 5) |
                    ((b4 & 0x60) >> 2)];

            // Consume 3 MSB bits of b2, 1 MSB bit of b3, b4
            b2 >>= 5;

            System.Diagnostics.Debug.Assert((b2 & 0xF8) == 0, "Unexpected set bits");

            if ((b3 & 0x80) != 0)
                b2 |= 0x08;
            if ((b4 & 0x80) != 0)
                b2 |= 0x10;

            chars[7] = (char)Base32Char[b2];

            // Set the file extension separator
            chars[8] = '.';

            // Consume the 5 Least significant bits of the remaining 3 bytes
            chars[9] = (char)Base32Char[bytes[5] & 0x1F];
            chars[10] = (char)Base32Char[bytes[6] & 0x1F];
        }

        public static string? GetFileNameWithoutExtension(string? path)
        {
            if (path == null) return null;
            string fileName = GetFileName(path)!;
            int dot = fileName.LastIndexOf('.');
            return dot < 0 ? fileName : fileName.Substring(0, dot);
        }

        public static string? GetExtension(string? path)
        {
            if (path == null) return null;
            int n = path.Length;
            for (int i = n - 1; i >= 0; i--)
            {
                char c = path[i];
                if (c == '.')
                    return (i == n - 1) ? string.Empty : path.Substring(i);
                if (c == DirectorySeparatorChar)
                    return string.Empty;
            }
            return string.Empty;
        }
    }
}
