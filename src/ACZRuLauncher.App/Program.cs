using System;
using System.Runtime.InteropServices;
using Avalonia;

namespace ACZRuLauncher
{
    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            // Прогрев задач .NET, пока окна нет. Первая задача процесса один раз настраивает трассировку и при этом разбирает сообщения
            // окна; придись это на открытое окно — оно ждало бы поток отрисовки, а тот конца настройки, и лаунчер завис бы навсегда
            System.Threading.Tasks.Task.Run(() => { }).Wait();
            // --backup-dir <папка>: журнал и все данные лаунчера тоже туда, настоящая папка не трогается
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "--backup-dir") ACZRuLauncher.Core.AppData.Root = System.IO.Path.GetFullPath(args[i + 1].Trim('"', '\''));
            // --updated-from <старый exe> [--started <событие>]: мы — свежескачанная версия. Старый файл убираем, только когда открылись
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == ACZRuLauncher.Core.SelfUpdate.UpdatedFromArg) _oldExe = args[i + 1].Trim('"', '\'');
                if (args[i] == ACZRuLauncher.Core.SelfUpdate.StartedArg) _startedEvent = args[i + 1];
            }
            if (Array.Exists(args, a => a.StartsWith("--selftest", StringComparison.Ordinal))) Started().Wait();
            // --selftest <ACZero> [--pack <zip|папка>] [--backup-dir <папка>]: установить → проверить → удалить → проверить, без окна
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "--selftest") return SelfTest.Run(args, args[i + 1].Trim('"', '\''), SelfTest.Mode.Full);
            // --selftest-install / --selftest-remove <ACZero>: только поставить / только снять (ручная сверка с Python)
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "--selftest-install") return SelfTest.Run(args, args[i + 1].Trim('"', '\''), SelfTest.Mode.InstallOnly);
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "--selftest-remove") return SelfTest.Run(args, args[i + 1].Trim('"', '\''), SelfTest.Mode.RemoveOnly);
            // --selftest-channel [--log f]: канал (release/dev) и лента обновлений этой сборки в лог
            if (Array.IndexOf(args, "--selftest-channel") >= 0) return SelfTest.RunChannel(args);
            // --selftest-update <url latest.json> [--swap [аргументы новому exe]]: проверка/скачивание/подмена без окна
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "--selftest-update") return SelfTest.RunUpdate(args, i + 1);
            try
            {
                NativeLoader.Ensure();
                var app = BuildAvaloniaApp();
                // снимок рисуем без видеокарты: с ней окно за краем экрана иногда виснет или падает при закрытии
                if (Array.IndexOf(args, "--shot") >= 0) app = app.With(new Win32PlatformOptions { RenderingMode = new[] { Win32RenderingMode.Software } });
                return app.StartWithClassicDesktopLifetime(args);
            }
            catch (Exception ex)
            {
                // окно без консоли: падение на старте иначе было бы немым
                try
                {
                    var log = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(Program).Assembly.Location) ?? ".", "ACZRuLauncher.log");
                    System.IO.File.AppendAllText(log, $"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n{ex}\n");
                }
                catch { }
                return 1;
            }
        }

        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);

        /// <summary>Окно закрыто, файлы дописаны — процесс завершается сразу. Обычный выход сначала останавливает .NET, а драйвер
        /// видеокарты ещё зовёт его код, и лаунчер иногда падал уже после закрытия (0xC0020001).</summary>
        internal static void Quit(int code) => TerminateProcess(GetCurrentProcess(), (uint)code);

        private static string? _oldExe, _startedEvent;

        /// <summary>Окно открылось (или пошёл прогон без окна): прежний exe об этом ждёт и закрывается, после него убираем файл.</summary>
        internal static System.Threading.Tasks.Task Started()
        {
            ACZRuLauncher.Core.SelfUpdate.ReportStarted(_startedEvent);
            var args = Environment.GetCommandLineArgs();
            bool show = Array.IndexOf(args, "--shot") >= 0 || Array.IndexOf(args, "--demo") >= 0;      // показ на диск не ходит
            return System.Threading.Tasks.Task.Run(() =>
            {
                if (show && _oldExe == null) return;
                // без ключа — прошлый раз новый лаунчер закрыли раньше, чем прежний удалился
                ACZRuLauncher.Core.SelfUpdate.CleanupOld(_oldExe ?? args[0] + ACZRuLauncher.Core.SelfUpdate.OldSuffix);
                ACZRuLauncher.Core.SelfUpdate.CleanStaging();                     // окно закрыли посреди закачки — недокачанное осталось
            });
        }

        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .LogToTrace();
    }
}
