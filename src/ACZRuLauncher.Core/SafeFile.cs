using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;

namespace ACZRuLauncher.Core
{
    /// <summary>
    /// Небольшие файлы, которые обязаны пережить отключение питания: резервная копия и записи лаунчера. Под своим именем файл
    /// появляется только целым, и метод возвращается, когда и байты, и само переименование уже на диске. Это важно, потому что
    /// следом меняются файлы игры, а она часто на другом диске: порядок записи между дисками Windows не обещает.
    /// </summary>
    internal static class SafeFile
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string from, string to, int flags);
        private const int ReplaceExisting = 1, WriteThrough = 8;

        public static void Write(string path, byte[] data) => Write(path, f => f.Write(data, 0, data.Length));

        public static void WriteJson<T>(string path, T value) => Write(path, f => new DataContractJsonSerializer(typeof(T)).WriteObject(f, value));

        private static void Write(string path, Action<FileStream> fill)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                fill(f);
                f.Flush(true);
            }
            if (MoveFileEx(tmp, path, ReplaceExisting | WriteThrough)) return;
            var why = new Win32Exception(Marshal.GetLastWin32Error());
            try { File.Delete(tmp); } catch { /* перепишется в следующий раз */ }
            throw new IOException($"{Path.GetFileName(path)}: {why.Message}", why);
        }
    }
}
