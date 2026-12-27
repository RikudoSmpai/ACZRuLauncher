using System.IO;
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
