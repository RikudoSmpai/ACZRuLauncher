using System;
using System.IO;

namespace ACZRuLauncher.Core
{
    /// <summary>Папка данных лаунчера: журнал, резервные копии, закачка новой версии. Одно место на всю программу:
    /// тесты и пробы на копиях (--backup-dir) уводят её к себе и настоящую не трогают.</summary>
    public static class AppData
    {
        public static string Root { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ACZRuLauncher");

        /// <summary>Резервные копии: по папке на каждую папку игры.</summary>
        public static string Backups => Path.Combine(Root, "backup");
    }
}
