using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ACZRuLauncher.Core;
using Xunit;

namespace ACZRuLauncher.Tests
{
    /// <summary>Чего окно не даёт сделать посреди записи. Самого окна здесь нет, только его логика.</summary>
    public class WindowGuardTests
    {
        internal static async Task<MainViewModel> Open(InstallerTests.World w)
        {
            var vm = new MainViewModel(Path.Combine(w.Game, "нет.exe"), w.PackDir, null, false, w.Game);
            await Idle(vm);
            return vm;
        }

        internal static async Task Idle(MainViewModel vm) { do await Task.Delay(20); while (vm.IsBusy); }

        /// <summary>Дождаться. На сервере сборки всё медленнее, чем дома, поэтому срок с запасом, а ошибка говорит, чего ждали.</summary>
        internal static async Task Until(System.Func<bool> yes, string what)
        {
            for (var sw = Stopwatch.StartNew(); !yes(); await Task.Delay(5)) Assert.True(sw.ElapsedMilliseconds < 30000, "не дождались: " + what);
        }

        [Fact]
        public async Task WhileWriting_WindowStays_PathIsLocked()
        {
            InstallerTests.World w = InstallerTests.Make(), other = InstallerTests.Make();
            var vm = await Open(w);
            Assert.True(vm.MayClose() && vm.PathEnabled && !vm.CloseNoteVisible);
            foreach (var act in new System.Func<Task>[] { vm.PrimaryAsync, vm.RemoveAsync })
            {
                vm.AboutOpen = true;
                var run = act();
                Assert.True(vm.IsInstalling && !vm.PathEnabled);
                Assert.False(vm.MayClose());
                Assert.True(vm.CloseNoteVisible && !vm.AboutOpen);
                Assert.StartsWith("Дождитесь конца записи", vm.CloseNote);
                vm.GamePath = other.Game;                                         // выбор папки мог открыться раньше
                Assert.Equal(w.Game, vm.GamePath);
                await run;
                Assert.True(vm.MayClose() && vm.PathEnabled && !vm.CloseNoteVisible && !vm.IsError);
            }
            InstallerTests.AssertOriginal(w); InstallerTests.AssertOriginal(other);
            vm.GamePath = other.Game; await Idle(vm);
            Assert.True(vm.IsInstall);
        }

        /// <summary>Пока тест держит файл, лаунчер ждёт его сколько нужно: на медленной машине обычные для тестов полторы секунды кончаются раньше.</summary>
        private sealed class Patience : System.IDisposable
        {
            private readonly int _was = BusyFile.WaitMs;
            public Patience() { BusyFile.WaitMs = 60000; }
            public void Dispose() { BusyFile.WaitMs = _was; }
        }

        /// <summary>Запись встала насовсем: первое нажатие предупреждает, второе закрывает. Выключение Windows — не нажатие.</summary>
        [Fact]
        public async Task StuckForMinutes_SecondPressCloses()
        {
            using var patience = new Patience();
            var w = InstallerTests.Make();
            var vm = await Open(w);
            Assert.InRange(vm.StuckAfter.TotalMilliseconds, SelfUpdate.StartMs + 30000, 5 * 60000);
            Task run;
            using (new FileStream(w.A, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                run = vm.PrimaryAsync();
                await Until(() => vm.ProgressStatus.StartsWith("Жду"), "файл занят, окно ждёт");
                Assert.Equal("Жду, пока освободится a.arc…", vm.ProgressStatus);
                Assert.True(vm.ProgressFraction > 0);                             // текст сменился, полоса на месте
                Assert.False(vm.MayClose()); Assert.False(vm.MayClose());         // стоит недавно: сколько ни жми
                Assert.StartsWith("Дождитесь конца записи", vm.CloseNote);
                vm.StuckAfter = System.TimeSpan.Zero;
                Assert.False(vm.MayClose(byWindows: true));
                Assert.False(vm.MayClose());
                Assert.Contains("нажмите ещё раз", vm.CloseNote);
                Assert.Contains("«Исправить»", vm.CloseNote);
                Assert.False(vm.MayClose(byWindows: true));                       // и согласие оно сбрасывает
                Assert.False(vm.MayClose());
                Assert.True(vm.MayClose());
            }
            // запись пошла дальше: прежнее предупреждение снято, второе нажатие снова ничего не закрывает
            await Until(() => !vm.ProgressStatus.StartsWith("Жду"), "файл свободен, запись пошла дальше");
            vm.StuckAfter = System.TimeSpan.FromMinutes(3);
            if (vm.BusyText != null) { Assert.DoesNotContain("ещё раз", vm.CloseNote); Assert.False(vm.MayClose()); }
            await run;
            Assert.True(vm.MayClose() && !vm.CloseNoteVisible && vm.BusyText == null && vm.IsReady);
        }

        /// <summary>После Late вести от полосы приходят с опозданием, всё остальное сразу.</summary>
        private sealed class LateBar : SynchronizationContext
        {
            public volatile bool Late;
            public override void Post(SendOrPostCallback d, object? state)
            {
                if (Late && d.Target is System.Progress<InstallProgress>) Task.Delay(1000).ContinueWith(_ => d(state));
                else d(state);
            }
        }

        /// <summary>«Готово» обогнало полосу: предупреждение о зависшей записи всё равно снято (так падала сборка на GitHub 28.12.2026).</summary>
        [Fact]
        public async Task DoneBeforeTheBar_WarningIsGone()
        {
            using var patience = new Patience();
            var w = InstallerTests.Make();
            var vm = await Open(w);
            var bar = new LateBar();
            Task run;
            using (new FileStream(w.A, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var own = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(bar);
                try { run = vm.PrimaryAsync(); } finally { SynchronizationContext.SetSynchronizationContext(own); }
                await Until(() => vm.ProgressStatus.StartsWith("Жду"), "файл занят, окно ждёт");
                vm.StuckAfter = System.TimeSpan.Zero;
                Assert.False(vm.MayClose());
                Assert.Contains("нажмите ещё раз", vm.CloseNote);
                vm.StuckAfter = System.TimeSpan.FromMinutes(3);
                bar.Late = true;
            }
            await Until(() => vm.ProgressStatus == "Готово" || vm.BusyText == null, "запись закончилась");
            Assert.DoesNotContain("ещё раз", vm.CloseNote);
            await run;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern System.IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, System.IntPtr parent, System.IntPtr menu, System.IntPtr inst, System.IntPtr p);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(System.IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool ShutdownBlockReasonQuery(System.IntPtr h, StringBuilder? text, ref int size);

        [Fact]
        public void Shutdown_WindowsKnowsTheReason()
        {
            var h = CreateWindowEx(0, "STATIC", "тест", 0, 0, 0, 1, 1, System.IntPtr.Zero, System.IntPtr.Zero, System.IntPtr.Zero, System.IntPtr.Zero);   // невидимое
            try
            {
                string? Reason() { int n = 256; var s = new StringBuilder(n); return ShutdownBlockReasonQuery(h, s, ref n) ? s.ToString() : null; }
                Assert.Null(Reason());
                ShutdownBlock.Set(h, "Идёт запись");
                Assert.Equal("Идёт запись", Reason());
                ShutdownBlock.Set(h, null);
                Assert.Null(Reason());
            }
            finally { DestroyWindow(h); }
        }

        [Fact]
        public async Task AfterError_WindowClosesAgain()
        {
            var w = InstallerTests.Make();
            var vm = await Open(w);
            using (new FileStream(w.D, FileMode.Open, FileAccess.Read, FileShare.Read)) await vm.PrimaryAsync();
            Assert.Contains("d.arc", vm.Hint);
            Assert.True(vm.MayClose() && !vm.CloseNoteVisible);
        }
    }
}
