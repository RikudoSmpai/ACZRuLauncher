using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace ACZRuLauncher.Core
{
    /// <summary>
    /// Открыть файл игры на запись, если его ненадолго занял кто-то ещё: второе окно лаунчера считает сумму, смотрит антивирус.
    /// Ждём несколько секунд и говорим об этом в окне; дальше — обычная ошибка «занят».
    /// </summary>
    internal static class BusyFile
    {
        /// <summary>Сколько ждать. Тесты ставят меньше.</summary>
        internal static int WaitMs = DefaultWaitMs;
        internal const int DefaultWaitMs = 12000;

        public static T Open<T>(string path, Func<T> open, IProgress<InstallProgress> progress)
        {
            var name = Path.GetFileName(path);
            bool told = false;
            for (var sw = Stopwatch.StartNew(); ; Thread.Sleep(200))
            {
                try
                {
                    var f = open();
                    if (told) progress.Report(new InstallProgress($"Записываю {name}…", double.NaN));
                    return f;
                }
                catch (IOException ex) when (IsBusy(ex) && sw.ElapsedMilliseconds < WaitMs)
                {
                    if (told) continue;
                    told = true;
                    InstallLog.Write($"{name}: занят другой программой, жду");
                    progress.Report(new InstallProgress($"Жду, пока освободится {name}…", double.NaN));
                }
            }
        }

        /// <summary>Файл открыт кем-то ещё или заперт его кусок.</summary>
        private static bool IsBusy(IOException ex) => (ex.HResult & 0xFFFF) == 32 || (ex.HResult & 0xFFFF) == 33;
    }
}
