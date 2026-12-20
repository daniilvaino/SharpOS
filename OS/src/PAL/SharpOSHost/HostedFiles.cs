using System.Runtime;
using OS.Hal;
using OS.Kernel.Memory;
using OS.Kernel.Threading;
using FileState = OS.PAL.SharpOSHost.CrtHeapStubs.FileState;

namespace OS.PAL.SharpOSHost
{
    // Changing files from the hosted runtime (step258): what PowerShell's
    // mkdir, New-Item, Set-Content, Remove-Item and Move-Item reach, and a
    // program's File.WriteAllText. Until now CreateDirectoryW answered
    // "already exists" to everything, DeleteFileW "not found", and a write
    // open was refused — so mkdir and rm said nothing and did nothing.
    //
    // The fork's shims carry the arguments (CreateFileW, WriteFile,
    // SetEndOfFile, SetFileInformationByHandle, DeleteFileW,
    // CreateDirectoryW, RemoveDirectoryW, MoveFileExW); the decisions are
    // here, over Fat32, as AppServiceBuilder.Files makes them for PE apps.
    // Every export answers with a Win32 error code, 0 for success.
    //
    // A file opened for writing is a FileState with no buffer and a Fat32
    // handle (FlagFatFile). A file opened only for reading stays what it was
    // — read whole at open, kept for good, since MapViewOfFile hands out the
    // buffer and a view outlives its handle.
    internal static unsafe class HostedFiles
    {
        public const int ErrorSuccess = 0, ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5,
                         ErrorInvalidHandle = 6, ErrorNotReady = 21, ErrorWriteFault = 29, ErrorReadFault = 30, ErrorSharingViolation = 32,
                         ErrorNotSupported = 50, ErrorFileExists = 80, ErrorInvalidParameter = 87, ErrorDiskFull = 112,
                         ErrorInvalidName = 123, ErrorDirNotEmpty = 145, ErrorAlreadyExists = 183, ErrorDirectory = 267;

        /// <summary>FileState.Flags: the handle is a Fat32 file, not a buffer read at open.</summary>
        public const uint FlagFatFile = 1;

        // CreateFileW's access bits that mean writing; FILE_WRITE_ATTRIBUTES
        // too — File.SetLastWriteTime opens with only that.
        private const uint GenericWrite = 0x40000000, GenericAll = 0x10000000,
                           FileWriteData = 0x2, FileAppendData = 0x4, FileWriteAttributes = 0x100;

        private const uint CreateNew = 1, CreateAlways = 2, OpenExisting = 3, OpenAlways = 4, TruncateExisting = 5;

        // The Fat32 files open now, and the path each was opened by (for
        // setting its time). Searched by value: CloseHandle is given any
        // handle the runtime has, and only these may be dereferenced.
        private static System.Collections.Generic.List<ulong> s_open;
        private static System.Collections.Generic.List<string> s_paths;
        // A last write time set on the handle (FileBasicInfo), for after the
        // close: Fat32.Close stamps the entry with the time of closing.
        private static System.Collections.Generic.List<uint> s_times;
        // Closed states, reused: a FileState is NativeArena memory, never freed.
        private static System.Collections.Generic.List<ulong> s_spare;

        /// <summary>A path as the hosted runtime spells it (C:\…, \\?\C:\…), as the volume takes it.</summary>
        internal static string FatPath(char* path)
        {
            if (path == null) return null;
            int len = 0;
            while (path[len] != 0) len++;
            char* p = path;
            if (len >= 4 && p[0] == '\\' && p[1] == '\\' && p[2] == '?' && p[3] == '\\') { p += 4; len -= 4; }
            if (len >= 2 && (p[0] == 'C' || p[0] == 'c') && p[1] == ':') { p += 2; len -= 2; }
            else if (len >= 2 && p[0] == '\\' && p[1] == '\\') { p += 1; len -= 1; }
            return len == 0 ? "\\" : string.FromUtf16(p, len);
        }

        /// <summary>
        /// The file index GetFileInformationByHandle reports. FAT has no inode
        /// numbers, so it is the path as FatPath gives it, separators unified
        /// and ASCII case folded, hashed (FNV-1a): two handles on one file
        /// agree, two files differ. Copy-Item refuses to copy a file onto
        /// itself by this. A renamed file gets a new index.
        /// </summary>
        internal static ulong IdentityOf(string fatPath)
        {
            if (fatPath == null) return 0;
            ulong h = 0xcbf29ce484222325UL;
            for (int i = 0; i < fatPath.Length; i++)
            {
                char c = fatPath[i];
                if (c == '/') c = '\\';
                else if (c >= 'a' && c <= 'z') c = (char)(c - 32);
                h = (h ^ c) * 0x100000001b3UL;
            }
            return h;
        }

        /// <summary>GetFileInformationByHandle: volume serial and file index of a file handle (0 for a console handle).</summary>
        [RuntimeExport("SharpOSHost_FileIdentity")]
        public static ulong FileIdentity(void* handle, uint* serial)
        {
            if (serial != null) *serial = FileSystemPolicy.VolumeSerial;
            if (handle == null || ConsoleWin32.IsStdHandle((ulong)handle)) return 0;
            return ((FileState*)handle)->Identity;
        }

        /// <summary>The same for a directory handle, which the PAL keeps by path.</summary>
        [RuntimeExport("SharpOSHost_PathIdentity")]
        public static ulong PathIdentity(char* path) => IdentityOf(FatPath(path));

        private static int FromChange(int change, bool directory)
            => change == Fat32.ChangeOk ? ErrorSuccess
             : change == Fat32.ChangeNotFound ? (directory ? ErrorPathNotFound : ErrorFileNotFound)
             : change == Fat32.ChangeBadName ? ErrorInvalidName
             : change == Fat32.ChangeNoRoom ? ErrorDiskFull
             : change == Fat32.ChangeBusy ? ErrorSharingViolation
             : change == Fat32.ChangeIsDirectory ? ErrorAccessDenied
             : change == Fat32.ChangeNotDirectory ? ErrorDirectory
             : change == Fat32.ChangeNotEmpty ? ErrorDirNotEmpty
             : change == Fat32.ChangeExists ? ErrorAlreadyExists
             : ErrorWriteFault;

        [RuntimeExport("SharpOSHost_CreateDirectory")]
        public static int CreateDirectory(char* path)
        {
            string p = FatPath(path);
            if (p == null) return ErrorInvalidParameter;
            if (!Fat32.Mounted) return ErrorNotReady;
            return FromChange(Fat32.CreateDirectory(p), directory: true);
        }

        [RuntimeExport("SharpOSHost_RemoveDirectory")]
        public static int RemoveDirectory(char* path)
        {
            string p = FatPath(path);
            if (p == null) return ErrorInvalidParameter;
            if (!Fat32.Mounted) return ErrorNotReady;
            return FromChange(Fat32.RemoveDirectory(p), directory: true);
        }

        /// <summary>DeleteFileW: a directory is refused (access denied), as on Windows.</summary>
        [RuntimeExport("SharpOSHost_DeleteFile")]
        public static int DeleteFile(char* path)
        {
            string p = FatPath(path);
            if (p == null) return ErrorInvalidParameter;
            if (!Fat32.Mounted) return ErrorNotReady;
            return FromChange(Fat32.DeleteFile(p), directory: false);
        }

        /// <summary>
        /// MoveFileExW. With MOVEFILE_REPLACE_EXISTING a file in the way goes
        /// first; a directory in the way stays, and the move is refused.
        /// </summary>
        [RuntimeExport("SharpOSHost_MoveFile")]
        public static int MoveFile(char* from, char* to, uint flags)
        {
            const uint ReplaceExisting = 1;
            string a = FatPath(from), b = FatPath(to);
            if (a == null || b == null) return ErrorInvalidParameter;
            if (!Fat32.Mounted) return ErrorNotReady;
            int change = Fat32.Rename(a, b);
            if (change == Fat32.ChangeExists && (flags & ReplaceExisting) != 0)
            {
                int removed = Fat32.DeleteFile(b);
                if (removed != Fat32.ChangeOk) return FromChange(removed, directory: false);
                change = Fat32.Rename(a, b);
            }
            return FromChange(change, directory: false);
        }

        /// <summary>
        /// CopyFileExW: the contents and, as on Windows, the last write time.
        /// A file in the way is replaced unless <paramref name="failIfExists"/>;
        /// a directory at either end is refused.
        /// </summary>
        [RuntimeExport("SharpOSHost_CopyFile")]
        public static int CopyFile(char* from, char* to, uint failIfExists)
        {
            string a = FatPath(from), b = FatPath(to);
            if (a == null || b == null) return ErrorInvalidParameter;
            if (!Fat32.Mounted) return ErrorNotReady;
            if (!Fat32.StatEntry(a, out _, out bool srcDir, out uint stamp)) return ErrorFileNotFound;
            if (srcDir) return ErrorAccessDenied;
            if (Fat32.StatEntry(b, out _, out bool dstDir, out _))
            {
                if (dstDir) return ErrorAccessDenied;
                if (failIfExists != 0) return ErrorFileExists;
            }

            int src = Fat32.Open(a, Fat32.OpenRead);
            if (src < 0) return OpenError(src);
            int dst = Fat32.Open(b, Fat32.OpenWrite);
            if (dst < 0) { Fat32.Close(src); return OpenError(dst); }

            int result = ErrorSuccess;
            byte* chunk = stackalloc byte[2048];
            while (true)
            {
                int n = Fat32.Read(src, chunk, 2048);
                if (n < 0) { result = ErrorReadFault; break; }
                if (n == 0) break;
                if (!Fat32.Write(dst, chunk, n)) { result = ErrorDiskFull; break; }
            }
            Fat32.Close(src);
            if (!Fat32.Close(dst) && result == ErrorSuccess) result = ErrorWriteFault;
            if (result != ErrorSuccess) { Fat32.DeleteFile(b); return result; }
            return Fat32.SetWriteTime(b, stamp) == Fat32.ChangeOk ? ErrorSuccess : ErrorWriteFault;
        }

        /// <summary>
        /// CreateFileW past the console names and directory handles. Reading
        /// goes the old way (CrtHeapStubs.FileOpen); writing opens a Fat32
        /// file. Null with *error set on failure; on success *error is 0, or
        /// ERROR_ALREADY_EXISTS when CREATE_ALWAYS/OPEN_ALWAYS found the file
        /// there, as Windows reports it.
        /// </summary>
        [RuntimeExport("SharpOSHost_FileCreate")]
        public static void* FileCreate(char* path, uint access, uint disposition, int* error)
        {
            int ignored;
            if (error == null) error = &ignored;
            *error = ErrorSuccess;
            string p = FatPath(path);
            if (p == null || disposition < CreateNew || disposition > TruncateExisting)
            {
                *error = ErrorInvalidParameter;
                return null;
            }

            bool write = (access & (GenericWrite | GenericAll | FileWriteData | FileAppendData | FileWriteAttributes)) != 0;
            bool exists = false, isDir = false;
            if (Fat32.Mounted) exists = Fat32.StatEntry(p, out _, out isDir, out _);

            if (!write)
            {
                // A disposition that makes the file makes it, then it is read
                // like any other (empty).
                if (Fat32.Mounted && !exists && disposition != OpenExisting && disposition != TruncateExisting)
                {
                    int made = Fat32.Open(p, Fat32.OpenWrite);
                    if (made < 0) { *error = OpenError(made); return null; }
                    Fat32.Close(made);
                }
                void* read = CrtHeapStubs.FileOpen(path);
                if (read == null) *error = isDir ? ErrorAccessDenied : ErrorFileNotFound;
                return read;
            }

            if (!Fat32.Mounted) { *error = ErrorNotReady; return null; }
            if (exists && isDir) { *error = ErrorAccessDenied; return null; }

            int mode;
            switch (disposition)
            {
                case CreateNew:
                    if (exists) { *error = ErrorFileExists; return null; }
                    mode = Fat32.OpenWrite;
                    break;
                case CreateAlways:
                    mode = Fat32.OpenWrite;
                    break;
                case OpenExisting:
                    if (!exists) { *error = ErrorFileNotFound; return null; }
                    mode = Fat32.OpenUpdate;
                    break;
                case OpenAlways:
                    mode = Fat32.OpenUpdate;
                    break;
                default: // TruncateExisting
                    if (!exists) { *error = ErrorFileNotFound; return null; }
                    mode = Fat32.OpenWrite;
                    break;
            }

            int h = Fat32.Open(p, mode);
            if (h < 0) { *error = OpenError(h); return null; }

            FileState* s = Register(h, p);
            if (s == null)
            {
                Fat32.Close(h);
                *error = 8; // ERROR_NOT_ENOUGH_MEMORY
                return null;
            }
            if (exists && (disposition == CreateAlways || disposition == OpenAlways)) *error = ErrorAlreadyExists;
            return s;
        }

        // Fat32.Open's statuses: -1 a missing directory on the way, -2 a bad
        // name, -3 no room, -5 open for writing elsewhere, else the disk.
        private static int OpenError(int status)
            => status == -1 ? ErrorPathNotFound
             : status == -2 ? ErrorInvalidName
             : status == -3 ? ErrorDiskFull
             : status == -5 ? ErrorSharingViolation
             : ErrorWriteFault;

        private static FileState* Register(int fat, string path)
        {
            FileState* s = null;
            Preemption.Suppress();
            try
            {
                s_open ??= new System.Collections.Generic.List<ulong>();
                s_paths ??= new System.Collections.Generic.List<string>();
                s_times ??= new System.Collections.Generic.List<uint>();
                s_spare ??= new System.Collections.Generic.List<ulong>();
                if (s_spare.Count > 0)
                {
                    s = (FileState*)s_spare[s_spare.Count - 1];
                    s_spare.RemoveAt(s_spare.Count - 1);
                }
            }
            finally { Preemption.Allow(); }

            if (s == null) s = (FileState*)NativeArena.Allocate((ulong)sizeof(FileState));
            if (s == null) return null;
            s->Buffer = null;
            s->Size = 0;
            s->Position = 0;
            s->Flags = FlagFatFile;
            s->FatHandle = fat;
            s->Identity = IdentityOf(path);

            Preemption.Suppress();
            try
            {
                s_open.Add((ulong)s);
                s_paths.Add(path);
                s_times.Add(0);
            }
            finally { Preemption.Allow(); }
            return s;
        }

        // The open Fat32 file behind a handle value, or null: found by value,
        // never by dereferencing what may be a console sentinel or a thread.
        private static FileState* Find(ulong handle, out string path)
        {
            path = null;
            Preemption.Suppress();
            try
            {
                int i = IndexOf(handle);
                if (i < 0) return null;
                path = s_paths[i];
                return (FileState*)handle;
            }
            finally { Preemption.Allow(); }
        }

        // Preemption suppressed by the caller.
        private static int IndexOf(ulong handle)
        {
            if (s_open == null) return -1;
            for (int i = 0; i < s_open.Count; i++)
                if (s_open[i] == handle) return i;
            return -1;
        }

        /// <summary>CloseHandle of a Fat32 file: its last data, its size and the FAT to the disk.</summary>
        internal static bool TryClose(ulong handle, out bool ok)
        {
            ok = false;
            int fat = 0;
            string path;
            uint stamp;
            Preemption.Suppress();
            try
            {
                int i = IndexOf(handle);
                if (i < 0) return false;
                path = s_paths[i];
                stamp = s_times[i];
                s_open.RemoveAt(i);
                s_paths.RemoveAt(i);
                s_times.RemoveAt(i);
                FileState* s = (FileState*)handle;
                fat = s->FatHandle;
                s->Flags = 0;
                s->FatHandle = 0;
                s_spare.Add(handle);
            }
            finally { Preemption.Allow(); }
            ok = Fat32.Close(fat);
            if (ok && stamp != 0) ok = Fat32.SetWriteTime(path, stamp) == Fat32.ChangeOk;
            return true;
        }

        internal static int Read(FileState* s, void* dst, uint count, uint* got)
        {
            int n = Fat32.Read(s->FatHandle, (byte*)dst, (int)count);
            if (got != null) *got = n < 0 ? 0 : (uint)n;
            return n < 0 ? 0 : 1;
        }

        internal static uint Size(FileState* s)
        {
            long size = Fat32.SizeOf(s->FatHandle);
            return size < 0 ? 0u : (uint)size;
        }

        // origin: 0 FILE_BEGIN, 1 FILE_CURRENT, 2 FILE_END. Past the end is
        // allowed for a writer: the next write fills the gap with zeros.
        internal static long Seek(FileState* s, long distance, uint origin)
        {
            long from = origin == 0 ? 0
                      : origin == 1 ? Fat32.PositionOf(s->FatHandle)
                      : origin == 2 ? Fat32.SizeOf(s->FatHandle)
                      : -1;
            if (from < 0) return -1;
            long target = from + distance;
            return target < 0 ? -1 : Fat32.Seek(s->FatHandle, target);
        }

        /// <summary>
        /// WriteFile: a console handle to the console, a Fat32 file to the
        /// disk. <paramref name="offset"/> is the OVERLAPPED position .NET's
        /// FileStream writes at, -1 for "where the file is".
        /// </summary>
        [RuntimeExport("SharpOSHost_WriteFile")]
        public static int WriteFile(ulong handle, byte* buffer, uint count, uint* written, long offset)
        {
            if (written != null) *written = 0;
            if (ConsoleWin32.IsStdHandle(handle))
                return ConsoleWin32.WriteFile(handle, buffer, count, written) != 0 ? ErrorSuccess : ErrorInvalidHandle;
            FileState* s = Find(handle, out _);
            if (s == null) return ErrorInvalidHandle;
            if (count == 0) return ErrorSuccess;
            if (buffer == null) return ErrorInvalidParameter;
            if (offset >= 0 && Fat32.Seek(s->FatHandle, offset) < 0) return ErrorInvalidParameter;
            if (!Fat32.Write(s->FatHandle, buffer, (int)count)) return ErrorDiskFull;
            if (written != null) *written = count;
            return ErrorSuccess;
        }

        /// <summary>ReadFile at an OVERLAPPED position: moves there first. A buffer file or a Fat32 one.</summary>
        [RuntimeExport("SharpOSHost_FileSeekForRead")]
        public static int SeekForRead(void* handle, long offset)
        {
            if (handle == null || offset < 0) return ErrorInvalidParameter;
            if (ConsoleWin32.IsStdHandle((ulong)handle)) return ErrorSuccess;
            if (CrtHeapStubs.FileSetPosition(handle, offset, 0) >= 0) return ErrorSuccess;
            // Past the end of a file read at open: the read finds nothing, as
            // on Windows, instead of failing.
            return CrtHeapStubs.FileSetPosition(handle, 0, 2) < 0 ? ErrorInvalidParameter : ErrorSuccess;
        }

        /// <summary>
        /// SetEndOfFile (<paramref name="length"/> &lt; 0: at the position) and
        /// SetFileInformationByHandle's end-of-file.
        /// </summary>
        [RuntimeExport("SharpOSHost_FileSetLength")]
        public static int SetLength(ulong handle, long length)
        {
            FileState* s = Find(handle, out _);
            if (s == null) return ErrorAccessDenied;
            if (length < 0) length = Fat32.PositionOf(s->FatHandle);
            return Fat32.SetLength(s->FatHandle, length) ? ErrorSuccess : ErrorDiskFull;
        }

        /// <summary>
        /// SetFileInformationByHandle. FileBasicInfo (0): the last write time
        /// (FAT keeps one, to two seconds). FileAllocationInfo (5): a hint
        /// File.WriteAllText gives before writing — FAT allocates as it goes,
        /// nothing to do. FileEndOfFileInfo (6): the length. Others: not
        /// supported.
        /// </summary>
        [RuntimeExport("SharpOSHost_FileSetInformation")]
        public static int SetInformation(ulong handle, int infoClass, byte* info, uint size)
        {
            const int FileBasicInfo = 0, FileAllocationInfo = 5, FileEndOfFileInfo = 6;
            if (info == null) return ErrorInvalidParameter;
            FileState* s = Find(handle, out _);
            if (s == null) return ErrorInvalidHandle;
            switch (infoClass)
            {
                case FileAllocationInfo:
                    return size < 8 ? ErrorInvalidParameter : ErrorSuccess;
                case FileEndOfFileInfo:
                    if (size < 8) return ErrorInvalidParameter;
                    long length = *(long*)info;
                    if (length < 0) return ErrorInvalidParameter;
                    return Fat32.SetLength(s->FatHandle, length) ? ErrorSuccess : ErrorDiskFull;
                case FileBasicInfo:
                    if (size < 0x24) return ErrorInvalidParameter;
                    // 0 and -1 mean "leave it", as on Windows.
                    long write = *(long*)(info + 0x10);
                    if (write == 0 || write == -1) return ErrorSuccess;
                    if (!TryStampOf(write, out uint stamp)) return ErrorInvalidParameter;
                    Preemption.Suppress();
                    try
                    {
                        int i = IndexOf(handle);
                        if (i >= 0) s_times[i] = stamp;
                    }
                    finally { Preemption.Allow(); }
                    return ErrorSuccess;
                default:
                    return ErrorNotSupported;
            }
        }

        // FAT keeps local time (Fat32.LocalOffsetMinutes east of UTC) to two
        // seconds, 1980…2107: date in the high 16 bits, time in the low.
        // FILETIME counts 100 ns from 1601-01-01 UTC.
        private const long FileTimeTo1970Seconds = 11644473600L;

        /// <summary>A FAT stamp as FILETIME; 0 (1601, "none") when the stamp is not a date.</summary>
        internal static long FileTimeOf(uint stamp)
        {
            uint date = stamp >> 16, time = stamp & 0xFFFF;
            int year = 1980 + (int)(date >> 9), month = (int)((date >> 5) & 15), day = (int)(date & 31);
            int hour = (int)(time >> 11), minute = (int)((time >> 5) & 63), second = (int)(time & 31) * 2;
            if (month < 1 || month > 12 || day < 1 || day > 31 || hour > 23 || minute > 59 || second > 59) return 0;
            long seconds = SharpOSHostClock.DaysSince1970(year, month, day) * 86400L
                         + hour * 3600L + minute * 60L + second
                         - Fat32.LocalOffsetMinutes * 60L;
            return (seconds + FileTimeTo1970Seconds) * 10_000_000L;
        }

        // FileTimeOf's reverse; false outside what FAT can hold.
        private static bool TryStampOf(long fileTime, out uint stamp)
        {
            stamp = 0;
            if (fileTime <= 0) return false;
            long seconds = fileTime / 10_000_000L - FileTimeTo1970Seconds + Fat32.LocalOffsetMinutes * 60L;
            if (seconds < 0) return false;
            long days = seconds / 86400L;
            long rest = seconds % 86400L;
            CivilFromDays(days, out int year, out int month, out int day);
            if (year < 1980 || year > 2107) return false;
            uint date = (uint)(((year - 1980) << 9) | (month << 5) | day);
            uint time = (uint)(((int)(rest / 3600) << 11) | ((int)(rest / 60 % 60) << 5) | (int)(rest % 60 / 2));
            stamp = (date << 16) | time;
            return true;
        }

        // civil_from_days (Howard Hinnant): days since 1970-01-01 → y/m/d.
        // The reverse of SharpOSHostClock.DaysSince1970.
        private static void CivilFromDays(long z, out int year, out int month, out int day)
        {
            z += 719468;
            long era = (z >= 0 ? z : z - 146096) / 146097;
            long doe = z - era * 146097;                                     // [0, 146096]
            long yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365; // [0, 399]
            long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);              // [0, 365]
            long mp = (5 * doy + 2) / 153;                                   // [0, 11]
            day = (int)(doy - (153 * mp + 2) / 5 + 1);
            month = (int)(mp < 10 ? mp + 3 : mp - 9);
            year = (int)(yoe + era * 400 + (month <= 2 ? 1 : 0));
        }
    }
}
