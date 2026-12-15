using System;
using System.IO;
using System.Text;

namespace Feedrion.MediaServer.Core
{
    /// <summary>Replace a file without ever leaving it missing: the new content
    /// is written beside it, flushed to disk, then swapped in. An interruption
    /// leaves either the old file or the new one, plus at worst a stray
    /// « .tmp » that the next write overwrites.</summary>
    internal static class AtomicFile
    {
        public const string TempSuffix = ".tmp";

        public static void WriteAllText(string path, string text)
        {
            var temp = path + TempSuffix;
            var bytes = new UTF8Encoding(false).GetBytes(text);
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (!File.Exists(path))
            {
                File.Move(temp, path);
                return;
            }
            try
            {
                File.Replace(temp, path, null);
            }
            catch (Exception e) when (e is PlatformNotSupportedException || e is IOException)
            {
                // A file system without an atomic replace (some network
                // shares): copy over, the old content stays until then.
                File.Copy(temp, path, true);
                File.Delete(temp);
            }
        }

        public static void Delete(string path)
        {
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + TempSuffix)) File.Delete(path + TempSuffix);
        }
    }
}
