using System.IO;
using System.Linq;
using System.Threading;
using ACZRuLauncher.Core;
using Xunit;

namespace ACZRuLauncher.Tests
{
    public class SafeFileTests
    {
        [Fact]
        public void Write_ReplacesWhole_FailureKeepsOldFile()
        {
            var dir = Path.Combine(TestDir.New(), "новая папка");
            var p = Path.Combine(dir, "a.bin");
            SafeFile.Write(p, new byte[] { 1, 2, 3 });
            SafeFile.Write(p, new byte[] { 4 });
            Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(p));
            using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read))       // файл держит другая программа
                Assert.ThrowsAny<IOException>(() => SafeFile.Write(p, new byte[] { 5 }));
            Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(p));
            Assert.Equal(new[] { p }, Directory.GetFiles(dir));                             // временных файлов не осталось
        }

        [Fact]
        public void Backup_IsOnDiskBeforeFirstWrite()
        {
            var w = InstallerTests.Make();
            var inst = w.Installer();
            string[] seen = null!;
            inst.AfterTableWritten = name => { if (name == "a.arc") seen = Directory.GetFiles(w.Backup).Select(Path.GetFileName).OrderBy(x => x).ToArray()!; };
            inst.Install(new System.Progress<InstallProgress>(), CancellationToken.None);
            // к первой записи в игру готовы копии обоих архивов и суммы будущих файлов, целые и под своими именами
            Assert.Equal(new[] { "a.arc", "d.arc" }.SelectMany(a => new[] { a + ".backup.json", a + ".next.json", a + ".table.bin", a + ".trailer.bin" }), seen);
        }
    }
}
