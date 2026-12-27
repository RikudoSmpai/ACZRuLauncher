using System;
using System.IO;
using System.Runtime.CompilerServices;
using ACZRuLauncher.Core;
using Xunit;

namespace ACZRuLauncher.Tests
{
    /// <summary>До первого теста папка данных лаунчера уходит в вывод сборки: настоящие журнал и резервные копии тесты не трогают.</summary>
    internal static class TestData
    {
        [ModuleInitializer]
        internal static void Init()
        {
            AppData.Root = Path.Combine(TestDir.New(), "appdata");
            BusyFile.WaitMs = 1500;                                               // тесты с занятым файлом не ждут настоящие 12 секунд
        }
    }

    public class AppDataTests
    {
        [Fact]
        public void Tests_DoNotUseRealDataFolder()
        {
            var real = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            InstallLog.Write("проверка журнала");
            Assert.True(File.Exists(Path.Combine(AppData.Root, "install.log")));
            foreach (var p in new[] { InstallLog.Path, SelfUpdate.StagingDir, TranslationInstaller.DefaultBackupDir(@"C:\ACZero") })
            {
                Assert.StartsWith(AppData.Root, p);
                Assert.False(p.StartsWith(real, StringComparison.OrdinalIgnoreCase));
            }
        }
    }
}

namespace System.Runtime.CompilerServices
{
    /// <summary>В .NET Framework этого атрибута нет, компилятору хватает своего.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class ModuleInitializerAttribute : Attribute { }
}
