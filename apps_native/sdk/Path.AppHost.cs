// System.IO.Path, the app tier's part (release 0.1): what asks the file
// system. The rest is std's (std-no-runtime/Bcl/Path.cs).

namespace System.IO
{
    public static partial class Path
    {
        /// <summary>Whether a file or a directory is at <paramref name="path"/>; false for null or empty, as in BCL.</summary>
        public static bool Exists(string? path)
            => !string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path));

        // Ported from dotnet/runtime Path.Unix.cs GetTempFileName (.NET 10, the
        // fork): the same name, GetTempPath() + "tmpXXXXXX.tmp", created empty
        // and closed; no temporary folder is an error about the folder, as
        // there (ENOENT with isDirError).
        // SharpOS cut: mkstemps (libc) — the six characters drawn here, from
        // mkstemps' alphabet, and the file made with FileMode.CreateNew; a
        // name already taken is drawn again, as mkstemps does.
        public static string GetTempFileName()
        {
            const string Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            string tempPath = GetTempPath();
            if (!Directory.Exists(tempPath))
                throw new DirectoryNotFoundException("Could not find a part of the path '" + tempPath + "'.");

            Span<byte> random = stackalloc byte[6];
            Span<char> name = stackalloc char[13];
            "tmpXXXXXX.tmp".AsSpan().CopyTo(name);
            for (int attempt = 0; attempt < 100; attempt++)
            {
                System.Security.Cryptography.RandomNumberGenerator.Fill(random);
                for (int i = 0; i < random.Length; i++) name[3 + i] = Alphabet[random[i] % Alphabet.Length];
                string path = tempPath + name.ToString();
                if (Exists(path)) continue;
                new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite).Dispose();
                return path;
            }
            throw new IOException("The file '" + tempPath + "tmpXXXXXX.tmp' could not be created: every name tried exists.");
        }
    }
}
