using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ACZRuLauncher.Core;
using ACZRuLauncher.Core.Arc;
using ACZRuLauncher.Core.Pack;
using Xunit;

namespace ACZRuLauncher.Tests
{
    /// <summary>Установка, проверка, откат на синтетической «игре»: a.arc + d.arc, пакет с bin и png.</summary>
    public class InstallerTests
    {
        internal sealed class World
        {
            public string Game = "", Backup = "", PackDir = "";
            public byte[] OrigA = Array.Empty<byte>(), OrigD = Array.Empty<byte>();
            public List<Synthetic.PackEntry> Entries = new List<Synthetic.PackEntry>();
            public string A => Path.Combine(Game, "a.arc");
            public string D => Path.Combine(Game, "d.arc");

            public TranslationInstaller Installer(string? packDir = null)
            {
                var pack = RuPack.OpenPath(packDir ?? PackDir);
                return new TranslationInstaller(pack, Game, Backup) { IsGameRunning = () => false };
            }
        }

        private static readonly IProgress<InstallProgress> NoProgress = new Progress<InstallProgress>(_ => { });

        internal static World Make(string version = "t-1", Func<PackFile, PackFile>? tamper = null)
        {
            var root = TestDir.New();
            var w = new World { Game = Path.Combine(root, "ACZero"), Backup = Path.Combine(root, "backup"), PackDir = Path.Combine(root, "pack") };
            Directory.CreateDirectory(w.Game);

            int pw = 40, ph = 20;
            var pngRaw = Synthetic.Noise(11, pw * ph * 3);
            var png = Synthetic.BuildPng(pw, ph, 2, pngRaw);
            var aFiles = new List<Synthetic.FileSpec>
            {
                new Synthetic.FileSpec { Name = "data/caption/uk/m01.bin", Raw = Synthetic.Text(21, 9000), Compress = true },
                new Synthetic.FileSpec { Name = "data/caption/us/m01.bin", Raw = Synthetic.Text(21, 9000), Compress = true },
                new Synthetic.FileSpec { Name = "data/radio/m01.bin", Raw = Synthetic.Text(22, 30000), Compress = true },
                new Synthetic.FileSpec { Name = "extratex/manual/000.png", Raw = png },
                new Synthetic.FileSpec { Name = "data/other.bin", Raw = Synthetic.Noise(23, 4096) },
            };
            var dFiles = new List<Synthetic.FileSpec>
            {
                new Synthetic.FileSpec { Name = "select.msa", Raw = Synthetic.Text(31, 20000), Compress = true },
                new Synthetic.FileSpec { Name = "pause/supply.fhm", Raw = Synthetic.Text(32, 5000), Compress = true },
            };
            w.OrigA = Synthetic.BuildArc(aFiles);
            w.OrigD = Synthetic.BuildArc(dFiles, 0x11111111, 0x22222222, 0x33333333);
            File.WriteAllBytes(w.A, w.OrigA);
            File.WriteAllBytes(w.D, w.OrigD);

            byte[] Edit(byte[] src, int seed, int growBy)
            {
                var o = src.ToList();
                o.RemoveRange(src.Length / 3, 200);
                o.InsertRange(src.Length / 3, Synthetic.Text(seed, 200 + growBy));
                return o.ToArray();
            }
            var outPng = (byte[])pngRaw.Clone();
            for (int i = 300; i < 900; i++) outPng[i] = 0xEE;
            w.Entries = new List<Synthetic.PackEntry>
            {
                new Synthetic.PackEntry { Arc = "a.arc", Path = "data/caption/uk/m01.bin", Src = aFiles[0].Raw, Out = Edit(aFiles[0].Raw, 40, 1500) },
                new Synthetic.PackEntry { Arc = "a.arc", Path = "data/radio/m01.bin", Src = aFiles[2].Raw, Out = Edit(aFiles[2].Raw, 41, -50) },
                new Synthetic.PackEntry { Arc = "a.arc", Path = "extratex/manual/000.png", Src = png, Out = outPng, Png = true },
                new Synthetic.PackEntry { Arc = "d.arc", Path = "select.msa", Src = dFiles[0].Raw, Out = Edit(dFiles[0].Raw, 42, 333) },
            };
            Synthetic.WritePack(w.PackDir, version, new Dictionary<string, byte[]> { ["a.arc"] = w.OrigA, ["d.arc"] = w.OrigD }, w.Entries, tamper);
            return w;
        }

        internal static void AssertOriginal(World w)
        {
            Assert.Equal(Synthetic.Sha(w.OrigA), Hashing.Sha256File(w.A));
            Assert.Equal(Synthetic.Sha(w.OrigD), Hashing.Sha256File(w.D));
        }

        private static void AssertInstalledContent(World w)
        {
            foreach (var g in w.Entries.GroupBy(e => e.Arc))
            {
                var path = Path.Combine(w.Game, g.Key);
                using var arc = new AczArchive(path);
                Assert.Equal(Hashing.Scan(path).ChecksumCalc, arc.ChecksumStored());
                foreach (var e in g)
                {
                    var d = arc.Extract(e.Path);
                    Assert.Equal(e.Out, e.Png ? PngPixels.Decode(d).Raw : d);
                }
            }
            using (var a = new AczArchive(w.A))
            {
                Assert.Equal(Synthetic.Text(21, 9000), a.Extract("data/caption/us/m01.bin"));   // US не тронут
                Assert.Equal(Synthetic.Noise(23, 4096), a.Extract("data/other.bin"));
            }
        }

        [Fact]
        public void Install_Then_Remove_GivesOriginalSha()
        {
            var w = Make();
            var inst = w.Installer();
            Assert.Equal(Overall.NotInstalled, inst.Inspect().Overall);
            inst.Install(NoProgress, CancellationToken.None);
            Assert.Equal(Overall.Installed, inst.Inspect().Overall);
            Assert.True(new FileInfo(w.A).Length > w.OrigA.Length);
            AssertInstalledContent(w);

            inst.Install(NoProgress, CancellationToken.None);                 // повторно — ничего не делает
            Assert.Equal(Overall.Installed, inst.Inspect().Overall);

            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
            Assert.Equal(Overall.NotInstalled, inst.Inspect().Overall);
        }

        [Fact]
        public void Module_InstalledAfterArchives_RemovedWithThem_ForeignKept()
        {
            var w = Make();
            var man = Path.Combine(w.PackDir, "manifest.json");
            var json = File.ReadAllText(man);
            File.WriteAllText(man, json.Substring(0, json.Length - 1) + ",\"features\":[\"" + ExeModule.FontFeature + "\"]}");
            var dll = Path.Combine(w.Game, ExeModule.FileName);
            var mod = new ExeModule(System.Text.Encoding.ASCII.GetBytes("MZ synthetic module"), GameKind.SteamZero);

            var inst = w.Installer();
            inst.Module = mod;
            Assert.Equal(ModuleState.NotInstalled, inst.Inspect().Module);
            inst.Install(NoProgress, CancellationToken.None);
            Assert.Null(inst.ModuleMessage);
            Assert.Equal(mod.Dll, File.ReadAllBytes(dll));
            Assert.Equal(ModuleState.Installed, inst.Inspect().Module);
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
            Assert.False(File.Exists(dll));

            // чужой version.dll: перевод ставится, модуль — нет, файл не тронут ни установкой, ни удалением
            File.WriteAllBytes(dll, new byte[] { 1, 2, 3 });
            inst.Install(NoProgress, CancellationToken.None);
            Assert.Equal(Overall.Installed, inst.Inspect().Overall);
            Assert.Contains(ExeModule.FileName, inst.ModuleMessage);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(dll));
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(dll));
        }

        [Fact]
        public void ReadOnlyArchives_AttributeCleared_InstallAndRemoveWork()
        {
            var w = Make();
            File.SetAttributes(w.A, File.GetAttributes(w.A) | FileAttributes.ReadOnly);   // файлы раздачи торрента (Сёма 24.11)
            File.SetAttributes(w.D, File.GetAttributes(w.D) | FileAttributes.ReadOnly);
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            Assert.Equal(Overall.Installed, inst.Inspect().Overall);
            Assert.Equal((FileAttributes)0, File.GetAttributes(w.A) & FileAttributes.ReadOnly);
            File.SetAttributes(w.A, File.GetAttributes(w.A) | FileAttributes.ReadOnly);   // и на удалении
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        [Fact]
        public void ArchiveLocked_ClearErrorBeforeAnyWrite_NoRollbackAlarm()
        {
            var w = Make();
            var inst = w.Installer();
            InstallException ex;
            using (new FileStream(w.D, FileMode.Open, FileAccess.Read, FileShare.Read))      // d.arc держит другая программа
                ex = Assert.Throws<InstallException>(() => inst.Install(NoProgress, CancellationToken.None));
            Assert.Contains("d.arc", ex.Message);
            Assert.DoesNotContain("Вернуть оригинал", ex.Message);
            Assert.DoesNotContain("Установка не удалась", ex.Message);                      // упало на проверке, до записи
            AssertOriginal(w);
        }

        [Fact]
        public void FailureOnFirstArchive_SecondNotTouched_HonestMessage()
        {
            var w = Make();
            var inst = w.Installer();
            inst.AfterTableWritten = name => { if (name == "a.arc") throw new IOException("обрыв записи (тест)"); };
            var ex = Assert.Throws<InstallException>(() => inst.Install(NoProgress, CancellationToken.None));
            Assert.Contains("возвращены к оригиналу", ex.Message);
            Assert.DoesNotContain("не удалось —", ex.Message);
            AssertOriginal(w);
        }

        [Fact]
        public void FailureDuringWrite_RollsBackBothArchives()
        {
            var w = Make();
            var inst = w.Installer();
            inst.AfterTableWritten = name => { if (name == "d.arc") throw new IOException("обрыв записи (тест)"); };
            var ex = Assert.Throws<InstallException>(() => inst.Install(NoProgress, CancellationToken.None));
            Assert.Contains("возвращены к оригиналу", ex.Message);
            AssertOriginal(w);                                                 // a.arc уже был записан — откатился тоже
        }

        [Fact]
        public void InterruptedInstall_TableOnly_IsDetectedAndRolledBack()
        {
            var w = Make();
            var inst = w.Installer();
            // «процесс убит» после записи таблицы: исключение-маркер не ловится нашим откатом, если мы сами имитируем обрыв
            inst.Install(NoProgress, CancellationToken.None);
            // вернуть хвост к исходному, оставив новую таблицу = состояние «записана только таблица»
            var trailer = w.OrigA.Skip(w.OrigA.Length - 8).ToArray();
            using (var f = new FileStream(w.A, FileMode.Open, FileAccess.ReadWrite))
            {
                f.SetLength(w.OrigA.Length);
                f.Seek(w.OrigA.Length - 8, SeekOrigin.Begin); f.Write(trailer, 0, 8);
            }
            var st = inst.Inspect();
            Assert.Equal(ArcState.Interrupted, st.Archives.Single(a => a.Name == "a.arc").State);
            Assert.Equal(Overall.NeedsRepair, st.Overall);
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        [Fact]
        public void InterruptedInstall_PartialTail_InstallRepairs()
        {
            var w = Make();
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            using (var f = new FileStream(w.A, FileMode.Open, FileAccess.ReadWrite)) f.SetLength(w.OrigA.Length + 100);   // хвост дописан не весь
            Assert.Equal(ArcState.Interrupted, inst.Inspect().Archives.Single(a => a.Name == "a.arc").State);
            inst.Install(NoProgress, CancellationToken.None);                 // установка сама откатывает и ставит заново
            Assert.Equal(Overall.Installed, inst.Inspect().Overall);
            AssertInstalledContent(w);
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        /// <summary>Мод, который, как и мы, дописывает файлы в конец архива и правит таблицу.</summary>
        private static byte[] Mod(byte[] arc, params (string Path, byte[] Data)[] files)
        {
            var p = Path.Combine(TestDir.New(), "мод.arc");
            File.WriteAllBytes(p, arc);
            ArcPatch patch;
            using (var a = new AczArchive(p)) patch = ArcPatch.Build(a, files.ToDictionary(f => f.Path, f => f.Data));
            var o = arc.Take((int)patch.TailFileOffset).Concat(patch.TailNew).ToArray();
            patch.TableNew.CopyTo(o, patch.TableFileOffset);
            return o;
        }

        /// <summary>Перевод стоит в другой копии игры или стоял здесь раньше, а теперь в архиве чужой мод. Это не наш обрыв.</summary>
        [Fact]
        public void AppendingMod_IsForeign_NotOurInterruption()
        {
            foreach (var moved in new[] { false, true })
            {
                var w = Make();
                var data = Path.Combine(Path.GetDirectoryName(w.Game)!, "backups");
                w.Backup = Path.Combine(data, "1111");
                w.Installer().Install(NoProgress, CancellationToken.None);
                byte[] ours = File.ReadAllBytes(w.A), text = Synthetic.Text(90, 7000);
                if (moved) w.Backup = Path.Combine(data, "2222"); else w.Installer().Remove(NoProgress, CancellationToken.None);
                foreach (var mod in new[]
                {
                    Mod(w.OrigA, ("data/other.bin", Synthetic.Noise(91, 5000))),
                    Mod(w.OrigA, ("data/caption/uk/m01.bin", text)),              // тот же файл, что и у нас
                    Mod(ours, ("data/other.bin", Synthetic.Noise(92, 100))),      // поверх нашего перевода
                    Mod(ours, ("data/caption/uk/m01.bin", text)),
                })
                {
                    File.WriteAllBytes(w.A, mod); File.WriteAllBytes(w.D, w.OrigD);
                    var inst = w.Installer(); inst.OtherBackups = data;
                    Assert.Equal(ArcState.Foreign, inst.Inspect().Archives.Single(a => a.Name == "a.arc").State);
                    Assert.Throws<InstallException>(() => inst.Install(NoProgress, CancellationToken.None));
                    Assert.Throws<InstallException>(() => inst.Remove(NoProgress, CancellationToken.None));
                    Assert.Equal(mod, File.ReadAllBytes(w.A));
                }
            }
        }

        /// <summary>Настоящий обрыв в любом месте записи и снятия лаунчер чинит сам, как и раньше. Порядок, в котором куски попали на
        /// диск, при отключении питания любой.</summary>
        [Fact]
        public void RealInterruption_AnyPoint_IsStillRepaired()
        {
            var w = Make();
            w.Installer().Install(NoProgress, CancellationToken.None);
            byte[] done = File.ReadAllBytes(w.A), orig = w.OrigA;
            long at; int len;
            using (var arc = new AczArchive(w.A)) { at = arc.TableFileOffset; len = arc.TableLen; }
            int end = orig.Length - 8;
            byte[] Mix(int table, int tail, int size, bool zeros = false)         // сколько байт таблицы и хвоста новые
            {
                var o = new byte[size];
                Array.Copy(orig, o, Math.Min(orig.Length, size));
                Array.Copy(done, at, o, at, table);
                if (!zeros) Array.Copy(done, end, o, end, Math.Min(tail, size - end));
                return o;
            }
            var cuts = new List<byte[]>
            {
                Mix(1, 0, orig.Length), Mix(len / 2, 0, orig.Length), Mix(len, 0, orig.Length), Mix(len, 100, end + 100), Mix(len, 4, orig.Length),
                Mix(len, done.Length - end - 8, done.Length), Mix(len, done.Length - end - 1, done.Length), Mix(len, 0, done.Length, zeros: true),
                Mix(0, done.Length - end, done.Length), Mix(len / 2, done.Length - end, done.Length),            // хвост на диске, таблица нет; так же рвётся и снятие
                Mix(0, 8, orig.Length),
            };
            foreach (var dirty in cuts)
                foreach (var repair in new[] { true, false })
                {
                    File.WriteAllBytes(w.A, dirty); File.WriteAllBytes(w.D, w.OrigD);
                    foreach (var f in Directory.GetFiles(w.Backup, "*.installed.json")) File.Delete(f);
                    Assert.Equal(ArcState.Interrupted, w.Installer().Inspect().Archives.Single(a => a.Name == "a.arc").State);
                    if (repair) { w.Installer().Install(NoProgress, CancellationToken.None); Assert.Equal(done, File.ReadAllBytes(w.A)); }
                    w.Installer().Remove(NoProgress, CancellationToken.None);
                    AssertOriginal(w);
                }
        }

        /// <summary>1.0.2 записала архив целиком, а записать «установлено» не успела; потом лаунчер обновили вместе с переводом.</summary>
        [Fact]
        public void Launcher102_PowerLostBeforeRecord_IsRepaired()
        {
            var w = Make();
            w.Installer().Install(NoProgress, CancellationToken.None);
            foreach (var f in Directory.GetFiles(w.Backup, "*.installed.json")) File.WriteAllBytes(f, new byte[0]);
            File.WriteAllBytes(w.D, w.OrigD);
            var next = w.Installer(NextPack(w, "t-2", 900));
            Assert.Equal(Overall.NeedsRepair, next.Inspect().Overall);
            next.Install(NoProgress, CancellationToken.None);
            Assert.Equal(Overall.Installed, next.Inspect().Overall);
            next.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        [Fact]
        public void ForeignArchive_IsNotTouched()
        {
            var w = Make();
            var bytes = (byte[])w.OrigA.Clone();
            bytes[bytes.Length / 2] ^= 0xFF;                                   // «другой мод»
            File.WriteAllBytes(w.A, bytes);
            var inst = w.Installer();
            Assert.Equal(Overall.Foreign, inst.Inspect().Overall);
            var ex = Assert.Throws<InstallException>(() => inst.Install(NoProgress, CancellationToken.None));
            Assert.Contains("Проверить целостность", ex.Message);
            Assert.Equal(Synthetic.Sha(bytes), Hashing.Sha256File(w.A));
            Assert.Equal(Synthetic.Sha(w.OrigD), Hashing.Sha256File(w.D));     // и второй архив не тронут
        }

        [Fact]
        public void GameRunning_Refuses()
        {
            var w = Make();
            var inst = w.Installer();
            inst.IsGameRunning = () => true;
            var ex = Assert.Throws<InstallException>(() => inst.Install(NoProgress, CancellationToken.None));
            Assert.Contains("Игра запущена", ex.Message);
            AssertOriginal(w);
        }

        [Fact]
        public void WrongSource_RefusesBeforeWriting()
        {
            var w = Make(tamper: f => { if (f.Path == "select.msa") f.SrcSha256 = new string('0', 64); return f; });
            var inst = w.Installer();
            Assert.ThrowsAny<Exception>(() => inst.Install(NoProgress, CancellationToken.None));
            AssertOriginal(w);
            Assert.False(Directory.Exists(w.Backup) && Directory.GetFiles(w.Backup, "*.installed.json").Any());
        }

        [Fact]
        public void NewPackVersion_IsUpdate_AndReinstalls()
        {
            var w = Make("t-1");
            w.Installer().Install(NoProgress, CancellationToken.None);
            var w2Pack = Path.Combine(Path.GetDirectoryName(w.PackDir)!, "pack2");
            var e2 = w.Entries.Select(e => new Synthetic.PackEntry { Arc = e.Arc, Path = e.Path, Src = e.Src, Png = e.Png, Out = e.Out.Concat(new byte[e.Png ? 0 : 7]).ToArray() }).ToList();
            Synthetic.WritePack(w2Pack, "t-2", new Dictionary<string, byte[]> { ["a.arc"] = w.OrigA, ["d.arc"] = w.OrigD }, e2);
            var inst2 = w.Installer(w2Pack);
            Assert.Equal(Overall.NeedsUpdate, inst2.Inspect().Overall);
            inst2.Install(NoProgress, CancellationToken.None);
            Assert.Equal(Overall.Installed, inst2.Inspect().Overall);
            w.Entries = e2;
            AssertInstalledContent(w);
            inst2.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        /// <summary>Пакет-обновление: файлы длиннее прежних на grow байт.</summary>
        internal static string NextPack(World w, string version, int grow)
        {
            var dir = Path.Combine(Path.GetDirectoryName(w.PackDir)!, version);
            var e = w.Entries.Select(x => new Synthetic.PackEntry { Arc = x.Arc, Path = x.Path, Src = x.Src, Png = x.Png,
                                          Out = x.Out.Concat(Synthetic.Noise(77, x.Png ? 0 : grow)).ToArray() }).ToList();
            Synthetic.WritePack(dir, version, new Dictionary<string, byte[]> { ["a.arc"] = w.OrigA, ["d.arc"] = w.OrigD }, e);
            return dir;
        }

        [Fact]
        public void Update_LowSpaceOrBadPack_OldTranslationStays()
        {
            var w = Make("t-1");
            var one = w.Installer();
            one.Install(NoProgress, CancellationToken.None);
            byte[] a = File.ReadAllBytes(w.A), d = File.ReadAllBytes(w.D);
            var inst = w.Installer(NextPack(w, "t-2", 200000));                 // место кончится: новый перевод заметно больше
            long free = TranslationInstaller.Reserve;
            inst.DiskFree = _ => free;
            var ex = Assert.Throws<DiskSpaceException>(() => inst.Install(NoProgress, CancellationToken.None));
            Assert.Contains("Прежний перевод остался на месте", ex.Message);
            Assert.Equal(a, File.ReadAllBytes(w.A)); Assert.Equal(d, File.ReadAllBytes(w.D));
            Assert.Equal(Overall.NeedsUpdate, inst.Inspect().Overall);
            Assert.Equal(Overall.Installed, w.Installer().Inspect().Overall);  // записи тоже прежние

            // пакет не подходит к игре — тоже остаёмся с прежним переводом
            var bad = NextPack(w, "t-bad", 10);
            File.WriteAllBytes(Path.Combine(bad, "deltas", "d", "select.msa.acd"), new byte[50]);
            Assert.ThrowsAny<Exception>(() => w.Installer(bad).Install(NoProgress, CancellationToken.None));
            Assert.Equal(a, File.ReadAllBytes(w.A)); Assert.Equal(d, File.ReadAllBytes(w.D));

            // места ровно столько, сколько нужно; то, что лежало поверх прежнего перевода, даёт тот же файл, что и установка с нуля
            free = long.MaxValue; inst.Install(NoProgress, CancellationToken.None);
            byte[] a2 = File.ReadAllBytes(w.A), d2 = File.ReadAllBytes(w.D);
            long grow = a2.Length - a.Length + d2.Length - d.Length;
            one.Remove(NoProgress, CancellationToken.None); AssertOriginal(w);
            one.Install(NoProgress, CancellationToken.None);
            free = TranslationInstaller.Reserve + grow - 1;
            Assert.Throws<DiskSpaceException>(() => inst.Install(NoProgress, CancellationToken.None));
            free++;
            inst.Install(NoProgress, CancellationToken.None);
            Assert.Equal(a2, File.ReadAllBytes(w.A)); Assert.Equal(d2, File.ReadAllBytes(w.D));
            inst.Remove(NoProgress, CancellationToken.None); AssertOriginal(w);
            free = long.MaxValue;
            inst.Install(NoProgress, CancellationToken.None);
            Assert.Equal(a2, File.ReadAllBytes(w.A)); Assert.Equal(d2, File.ReadAllBytes(w.D));
        }

        /// <summary>Полон диск с данными лаунчера, а не с игрой: обновление не снимает прежний перевод.</summary>
        [Fact]
        public void Update_NoRoomForLauncherData_OldTranslationStays()
        {
            var w = Make("t-1");
            var one = w.Installer();
            one.DiskFree = p => p == w.Backup ? 0 : long.MaxValue;                // первая установка: игра не тронута
            Assert.Contains("с данными лаунчера", Assert.Throws<DiskSpaceException>(() => one.Install(NoProgress, CancellationToken.None)).Message);
            AssertOriginal(w);
            Assert.False(Directory.Exists(w.Backup));
            w.Installer().Install(NoProgress, CancellationToken.None);
            byte[] a = File.ReadAllBytes(w.A), d = File.ReadAllBytes(w.D);
            var inst = w.Installer(NextPack(w, "t-2", 900));
            void Refused(string text)
            {
                var ex = Assert.ThrowsAny<InstallException>(() => inst.Install(NoProgress, CancellationToken.None));
                Assert.Contains(text, ex.Message);
                Assert.Contains("Прежний перевод остался на месте", ex.Message);
                Assert.Equal(a, File.ReadAllBytes(w.A)); Assert.Equal(d, File.ReadAllBytes(w.D));
                Assert.Equal(Overall.Installed, w.Installer().Inspect().Overall);
            }
            inst.DiskFree = p => p == w.Backup ? 0 : long.MaxValue;
            Refused("с данными лаунчера");
            // места будто бы хватает, а запись не идёт: на имени временного файла стоит папка
            inst.DiskFree = _ => long.MaxValue;
            var wall = Directory.CreateDirectory(Path.Combine(w.Backup, "d.arc.next.json.tmp"));
            Refused("Не удалось записать данные лаунчера");
            wall.Delete();

            // резервная копия при обновлении не переписывается: её файлы можно даже запереть
            var copies = new[] { "a.arc", "d.arc" }.SelectMany(n => new[] { "table.bin", "trailer.bin", "backup.json" }.Select(x => Path.Combine(w.Backup, n + "." + x)))
                                                  .Select(p => new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read)).ToList();
            inst.Install(NoProgress, CancellationToken.None);
            copies.ForEach(f => f.Dispose());
            Assert.Equal(Overall.Installed, inst.Inspect().Overall);
            // негодная — переписывается
            inst.Remove(NoProgress, CancellationToken.None);
            File.WriteAllBytes(Path.Combine(w.Backup, "a.arc.table.bin"), new byte[3]);
            inst.Install(NoProgress, CancellationToken.None);
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        /// <summary>Питание отключили после записи архива, но до отметки «установлено»: файл целый и наш.</summary>
        [Fact]
        public void PowerLostAfterWrite_BeforeRecord_IsStillOurs()
        {
            var w = Make();
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            foreach (var n in new[] { "a.arc", "d.arc" }) File.Move(Path.Combine(w.Backup, n + ".installed.json"), Path.Combine(w.Backup, n + ".next.json"));
            Assert.Equal(Overall.Installed, inst.Inspect().Overall);
            Assert.True(File.Exists(Path.Combine(w.Backup, "a.arc.installed.json")));
            Assert.False(File.Exists(Path.Combine(w.Backup, "a.arc.next.json")));
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);

            // обновление: отключили, пока стоит прежний перевод, а запись о новом уже сделана
            inst.Install(NoProgress, CancellationToken.None);
            var next = w.Installer(NextPack(w, "t-2", 900));
            File.WriteAllText(Path.Combine(w.Backup, "a.arc.next.json"), "{\"patched_sha256\":\"будущая сумма\",\"patched_size\":1}");
            Assert.Equal(Overall.NeedsUpdate, next.Inspect().Overall);
            next.Install(NoProgress, CancellationToken.None);
            Assert.Equal(Overall.Installed, next.Inspect().Overall);
            next.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        [Fact]
        public void Repair_LowSpace_BrokenInstallIsRemoved()
        {
            var w = Make();
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            using (var f = new FileStream(w.A, FileMode.Open)) f.SetLength(w.OrigA.Length + 100);
            inst.DiskFree = _ => 0;
            var ex = Assert.Throws<DiskSpaceException>(() => inst.Install(NoProgress, CancellationToken.None));
            Assert.Contains("Оборванная установка убрана", ex.Message);
            AssertOriginal(w);
        }

        [Fact]
        public void GameMoved_TranslationIsStillOurs()
        {
            foreach (var broken in new[] { false, true })
            {
                var w = Make();
                var root = Path.GetDirectoryName(w.Game)!;
                string data = Path.Combine(root, "backups"), ini = MenuLanguage.IniPath(w.Game);
                Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
                File.WriteAllText(ini, "SystemLanguage=DE\r\n");
                w.Backup = Path.Combine(data, "1111");
                w.Installer().Install(NoProgress, CancellationToken.None);
                Assert.Equal("UK", MenuLanguage.Read(ini));
                if (broken) using (var f = new FileStream(w.A, FileMode.Open)) f.SetLength(w.OrigA.Length + 100);

                Directory.Move(w.Game, Path.Combine(root, "Другая папка"));
                w.Game = Path.Combine(root, "Другая папка"); w.Backup = Path.Combine(data, "2222");
                Assert.Equal(Overall.Foreign, w.Installer().Inspect().Overall);          // без поиска по соседям — как в 1.0.2
                Assert.False(Directory.Exists(w.Backup));
                var inst = w.Installer(); inst.OtherBackups = data;
                Assert.Equal(broken ? Overall.NeedsRepair : Overall.Installed, inst.Inspect().Overall);
                inst = w.Installer(); inst.Remove(NoProgress, CancellationToken.None);   // дальше хватает своей папки данных
                AssertOriginal(w);
                Assert.Equal("DE", MenuLanguage.Read(MenuLanguage.IniPath(w.Game)));
            }
        }

        /// <summary>Игру переносили и вернули в прежнюю папку, а язык меню за это время сменился.</summary>
        [Fact]
        public void GameMovedAndBack_LanguageIsTheLastOne()
        {
            var w = Make();
            string root = Path.GetDirectoryName(w.Game)!, data = Path.Combine(root, "backups"), home = w.Game, away = Path.Combine(root, "Другая папка");
            string Ini() => MenuLanguage.IniPath(w.Game);
            TranslationInstaller Open() { var i = w.Installer(); i.OtherBackups = data; i.Inspect(); return i; }
            void Move(string to) { Directory.Move(w.Game, to); w.Game = to; w.Backup = Path.Combine(data, to == home ? "1111" : "2222"); }
            w.Backup = Path.Combine(data, "1111");
            WriteIni(w, "SystemLanguage=DE\r\n");
            Open().Install(NoProgress, CancellationToken.None);
            // унесли с переводом, там сняли, вернули с языком FR
            Move(away);
            Open().Remove(NoProgress, CancellationToken.None);
            Assert.Equal("DE", MenuLanguage.Read(Ini()));
            MenuLanguage.Write(Ini(), "FR");
            Move(home);
            Open().Install(NoProgress, CancellationToken.None);
            // унесли и вернули, не снимая
            Move(away); Open(); Move(home); Open();
            Assert.Equal(Overall.Installed, Open().Inspect().Overall);
            Open().Remove(NoProgress, CancellationToken.None);
            Assert.Equal("FR", MenuLanguage.Read(Ini()));
            AssertOriginal(w);
        }

        /// <summary>Игру с переводом удалили и поставили заново в ту же папку: прежний язык от старой игры не нужен.</summary>
        [Fact]
        public void GameReinstalled_OldLanguageRecordIsNotTrusted()
        {
            var w = Make();
            WriteIni(w, "SystemLanguage=DE\r\n");
            w.Installer().Install(NoProgress, CancellationToken.None);
            File.WriteAllBytes(w.A, w.OrigA); File.WriteAllBytes(w.D, w.OrigD);
            WriteIni(w, "SystemLanguage=FR\r\n");
            w.Installer().Install(NoProgress, CancellationToken.None);
            w.Installer().Remove(NoProgress, CancellationToken.None);
            Assert.Equal("FR", MenuLanguage.Read(MenuLanguage.IniPath(w.Game)));
            // а после «Проверить целостность» в Steam в файле всё ещё наш UK, и запись верна
            w.Installer().Install(NoProgress, CancellationToken.None);
            File.WriteAllBytes(w.A, w.OrigA); File.WriteAllBytes(w.D, w.OrigD);
            w.Installer().Install(NoProgress, CancellationToken.None);
            w.Installer().Remove(NoProgress, CancellationToken.None);
            Assert.Equal("FR", MenuLanguage.Read(MenuLanguage.IniPath(w.Game)));
        }

        /// <summary>Игру скопировали: у обеих копий перевод и язык возвращаются как были.</summary>
        [Fact]
        public void GameCopied_BothKeepTheirRecords()
        {
            var w = Make();
            string root = Path.GetDirectoryName(w.Game)!, data = Path.Combine(root, "backups"), home = w.Game, copy = Path.Combine(root, "Копия");
            WriteIni(w, "SystemLanguage=DE\r\n");
            w.Backup = Path.Combine(data, "1111");
            w.Installer().Install(NoProgress, CancellationToken.None);
            foreach (var f in Directory.GetFiles(home, "*", SearchOption.AllDirectories))
            {
                var to = copy + f.Substring(home.Length);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!); File.Copy(f, to);
            }
            foreach (var (game, backup) in new[] { (copy, "2222"), (home, "1111") })
            {
                w.Game = game; w.Backup = Path.Combine(data, backup);
                var inst = w.Installer(); inst.OtherBackups = data;
                Assert.Equal(Overall.Installed, inst.Inspect().Overall);
                inst.Remove(NoProgress, CancellationToken.None);
                AssertOriginal(w);
                Assert.Equal("DE", MenuLanguage.Read(MenuLanguage.IniPath(game)));
            }
        }

        [Fact]
        public void ForeignFile_OtherBackupsDoNotMakeItOurs()
        {
            var w = Make();
            var data = Path.Combine(Path.GetDirectoryName(w.Game)!, "backups");
            w.Backup = Path.Combine(data, "1111");
            w.Installer().Install(NoProgress, CancellationToken.None);
            var bytes = File.ReadAllBytes(w.A); bytes[bytes.Length / 2] ^= 0xFF; File.WriteAllBytes(w.A, bytes);
            w.Backup = Path.Combine(data, "2222");
            var inst = w.Installer(); inst.OtherBackups = data;
            Assert.Equal(ArcState.Foreign, inst.Inspect().Archives.Single(a => a.Name == "a.arc").State);
            Assert.Throws<InstallException>(() => inst.Install(NoProgress, CancellationToken.None));
            Assert.Equal(bytes, File.ReadAllBytes(w.A));
            Assert.False(File.Exists(Path.Combine(w.Backup, "a.arc.backup.json")));
        }

        /// <summary>Данные, как их записал лаунчер 1.0.2 (текст его файлов): узнаём, обновляем, снимаем.</summary>
        [Fact]
        public void Data_FromLauncher102_StillWorks()
        {
            var w = Make();
            w.Installer().Install(NoProgress, CancellationToken.None);
            var pack = RuPack.OpenPath(w.PackDir);
            foreach (var (name, path, orig) in new[] { ("a.arc", w.A, w.OrigA), ("d.arc", w.D, w.OrigD) })
            {
                string B(string what) => Path.Combine(w.Backup, name + "." + what);
                long at; int len;
                using (var arc = new AczArchive(path)) { at = arc.TableFileOffset; len = arc.TableLen; }
                byte[] table = orig.Skip((int)at).Take(len).ToArray(), trailer = orig.Skip(orig.Length - 8).ToArray();
                File.WriteAllBytes(B("table.bin"), table); File.WriteAllBytes(B("trailer.bin"), trailer);
                File.WriteAllText(B("backup.json"), $"{{\"orig_sha256\":\"{Synthetic.Sha(orig)}\",\"orig_size\":{orig.Length},\"table_file_off\":{at},\"table_len\":{len}," +
                    $"\"table_sha256\":\"{Synthetic.Sha(table)}\",\"target\":\"C:\\\\ACZero\\\\{name}\",\"trailer_hex\":\"{Hashing.Hex(trailer)}\"}}");
                File.WriteAllText(B("installed.json"), $"{{\"launcher\":\"1.0.2\",\"pack_id\":\"{pack.Id}\",\"pack_version\":\"t-1\",\"patched_sha256\":\"{Hashing.Sha256File(path)}\"," +
                    $"\"patched_size\":{new FileInfo(path).Length},\"time\":\"2026-11-24 07:00:00\"}}");
            }
            Assert.Equal(Overall.Installed, w.Installer().Inspect().Overall);
            var next = w.Installer(NextPack(w, "t-2", 900));
            Assert.Equal(Overall.NeedsUpdate, next.Inspect().Overall);
            next.Install(NoProgress, CancellationToken.None);
            Assert.Equal(Overall.Installed, next.Inspect().Overall);
            next.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        [Fact]
        public void TwoLaunchers_SecondWaits_NothingTouched()
        {
            var w = Make();
            var one = w.Installer();
            InstallException? second = null;
            one.AfterTableWritten = name =>                                    // первый посреди записи, второй жмёт свои кнопки
            {
                if (name != "a.arc") return;
                var t = new Thread(() =>
                {
                    second = Assert.Throws<InstallException>(() => w.Installer().Install(NoProgress, CancellationToken.None));
                    Assert.Throws<InstallException>(() => w.Installer().Remove(NoProgress, CancellationToken.None));
                });
                t.Start(); t.Join();
            };
            one.Install(NoProgress, CancellationToken.None);
            Assert.Equal(GameLock.BusyText, second?.Message);
            Assert.Equal(Overall.Installed, one.Inspect().Overall);
            AssertInstalledContent(w);
            w.Installer().Remove(NoProgress, CancellationToken.None);          // первый закончил — путь свободен
            AssertOriginal(w);
        }

        /// <summary>Второе окно считает сумму как раз тогда, когда первое пишет: первое ждёт и заканчивает.</summary>
        [Fact]
        public void SecondWindowReads_FirstWaitsAndFinishes()
        {
            Assert.InRange(BusyFile.DefaultWaitMs, 10000, 15000);
            var w = Make();
            w.Installer().Install(NoProgress, CancellationToken.None);
            var said = new List<InstallProgress>();
            var log = new SyncProgress<InstallProgress>(x => { lock (said) said.Add(x); });
            void Read(string path)
            {
                var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                new Thread(() => { Thread.Sleep(700); f.Dispose(); }).Start();
            }
            var next = w.Installer(NextPack(w, "t-2", 900));
            next.AfterTableWritten = name => { if (name == "a.arc") Read(w.D); };
            Read(w.A);
            next.Install(log, CancellationToken.None);
            Assert.Equal(Overall.Installed, next.Inspect().Overall);
            Assert.Contains(said, x => x.Status == "Жду, пока освободится a.arc…");
            Assert.Contains(said, x => x.Status == "Жду, пока освободится d.arc…");
            Assert.Contains(said, x => x.Status == "Записываю d.arc…" && double.IsNaN(x.Fraction));
            Read(w.A);
            next.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        /// <summary>Пишет окно от администратора: обычному окну его замок даже открыть нельзя.</summary>
        [Fact]
        public void LockOfAdminWindow_SameClearText()
        {
            var w = Make();
            var rights = new System.Security.AccessControl.MutexSecurity();
            rights.SetSecurityDescriptorSddlForm("D:P(A;;GA;;;SY)");           // только система
            using var admin = new Mutex(false, GameLock.Name(w.Game), out _, rights);
            Assert.Throws<UnauthorizedAccessException>(() => new Mutex(false, GameLock.Name(w.Game)));
            foreach (var act in new Action[] { () => w.Installer().Install(NoProgress, CancellationToken.None), () => w.Installer().Remove(NoProgress, CancellationToken.None) })
                Assert.Equal(GameLock.BusyText, Assert.Throws<InstallException>(act).Message);
            AssertOriginal(w);
        }

        [Fact]
        public void SrcExtra_CopiesFromOtherFilesOfTheArchive()
        {
            var w = Make();
            // результат собирается из своего файла и участка соседнего (US) — как буквы из других файлов игры
            var src = Synthetic.Text(21, 9000);
            var us = Synthetic.Text(21, 9000);
            var radio = Synthetic.Text(22, 30000);
            var mine = System.Text.Encoding.ASCII.GetBytes("<<наши байты>>");
            var outBytes = src.Take(100).Concat(radio.Skip(500).Take(300)).Concat(mine).Concat(us.Skip(8000)).ToArray();
            var delta = new AcdDelta.Writer(outBytes.Length).Copy(0, 100).Copy(src.Length + us.Length + 500, 300).Add(mine)
                                                           .Copy(src.Length + 8000, 1000).ToArray();
            var e = w.Entries[0];
            e.Out = outBytes; e.Delta = delta;
            e.Extra = new List<(string, byte[])> { ("data/caption/us/m01.bin", us), ("data/radio/m01.bin", radio) };
            Directory.Delete(w.PackDir, true);
            Synthetic.WritePack(w.PackDir, "t-x", new Dictionary<string, byte[]> { ["a.arc"] = w.OrigA, ["d.arc"] = w.OrigD }, w.Entries);
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            AssertInstalledContent(w);
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);

            // повреждённая дельта (sha256 не тот) — отказ до записи
            var path = Path.Combine(w.PackDir, "deltas", "a", "data", "caption", "uk", "m01.bin.acd");
            var bad = File.ReadAllBytes(path); bad[bad.Length - 1] ^= 1; File.WriteAllBytes(path, bad);
            var ex = Assert.ThrowsAny<Exception>(() => w.Installer().Install(NoProgress, CancellationToken.None));
            Assert.Contains("дельта", ex.Message);
            AssertOriginal(w);
        }

        [Fact]
        public void MissingArchive_IsReported()
        {
            var w = Make();
            File.Delete(w.D);
            var inst = w.Installer();
            Assert.Equal(Overall.Missing, inst.Inspect().Overall);
            Assert.Throws<InstallException>(() => inst.Install(NoProgress, CancellationToken.None));
            Assert.Equal(Synthetic.Sha(w.OrigA), Hashing.Sha256File(w.A));
        }

        /// <summary>setting.ini как у Steam-версии Zero: CRLF, табы, комментарий со списком языков.</summary>
        private const string ZeroIni =
            "Resolution=1280x720\t;3840x2160 1920x1080 1280x720\r\n" +
            "ScreenMode=Windowed\t\t;Windowed Borderless\r\n" +
            "SystemLanguage=\t\t;JP US UK DE FR IT ES\r\n" +
            "SkipLauncher=False\t\t;True False\r\n";

        private static string WriteIni(World w, string text)
        {
            var p = MenuLanguage.IniPath(w.Game);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, System.Text.Encoding.ASCII.GetBytes(text));
            return p;
        }

        [Fact]
        public void Install_SetsMenuUk_Remove_RestoresIniByteForByte()
        {
            var w = Make();
            var ini = WriteIni(w, ZeroIni);
            var inst = w.Installer();
            var st0 = inst.Inspect();
            Assert.True(st0.MenuIniExists);
            Assert.Equal("", st0.MenuLanguageValue);
            Assert.False(st0.MenuRussian);

            inst.Install(NoProgress, CancellationToken.None);
            var st1 = inst.Inspect();
            Assert.True(st1.MenuRussian);
            Assert.Equal(ZeroIni.Replace("SystemLanguage=\t", "SystemLanguage=UK\t"), File.ReadAllText(ini));

            inst.Install(NoProgress, CancellationToken.None);                 // повторно — бэкап меню не перезаписан
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
            Assert.Equal(ZeroIni, File.ReadAllText(ini));
            Assert.False(File.Exists(Path.Combine(w.Backup, "setting.ini.backup.json")));
        }

        [Fact]
        public void Install_WithoutIni_KeepsGameFolderAsIs()
        {
            var w = Make();
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            var st = inst.Inspect();
            Assert.Equal(Overall.Installed, st.Overall);
            Assert.False(st.MenuIniExists);
            Assert.False(st.MenuRussian);
            Assert.False(Directory.Exists(Path.Combine(w.Game, "settings")));    // лаунчер файл не выдумывает
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }

        [Fact]
        public void Update_KeepsMenuBackupFromFirstInstall()
        {
            var w = Make("t-1");
            var ini = WriteIni(w, ZeroIni.Replace("SystemLanguage=\t", "SystemLanguage=US\t"));
            w.Installer().Install(NoProgress, CancellationToken.None);
            Assert.Equal("UK", MenuLanguage.Read(ini));
            var w2Pack = Path.Combine(Path.GetDirectoryName(w.PackDir)!, "pack2");
            var e2 = w.Entries.Select(e => new Synthetic.PackEntry { Arc = e.Arc, Path = e.Path, Src = e.Src, Png = e.Png, Out = e.Out.Concat(new byte[e.Png ? 0 : 7]).ToArray() }).ToList();
            Synthetic.WritePack(w2Pack, "t-2", new Dictionary<string, byte[]> { ["a.arc"] = w.OrigA, ["d.arc"] = w.OrigD }, e2);
            var inst2 = w.Installer(w2Pack);
            inst2.Install(NoProgress, CancellationToken.None);                // обновление: UK уже стоит, бэкап — прежний (US)
            Assert.Equal("UK", MenuLanguage.Read(ini));
            inst2.Remove(NoProgress, CancellationToken.None);
            Assert.Equal("US", MenuLanguage.Read(ini));
        }

        [Fact]
        public void Remove_LeavesMenuAlone_IfPlayerChangedIt()
        {
            var w = Make();
            var ini = WriteIni(w, ZeroIni);
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            MenuLanguage.Write(ini, "DE");                                    // игрок сам поставил немецкий
            inst.Remove(NoProgress, CancellationToken.None);
            Assert.Equal("DE", MenuLanguage.Read(ini));
            AssertOriginal(w);
        }

        private string MenuBackupFile(World w) => Path.Combine(w.Backup, "setting.ini.backup.json");

        /// <summary>Свежая установка: игру не запускали, setting.ini нет. Первый запуск создаёт его с пустым
        /// языком (или ключа нет / стоит US) — при открытии лаунчер включает UK, «Удалить» возвращает как было.</summary>
        [Theory]
        [InlineData("SystemLanguage=\t\t;JP US UK DE FR IT ES\r\n")]
        [InlineData("SystemLanguage=US\t\t;JP US UK DE FR IT ES\r\n")]
        [InlineData("")]
        public void Open_AfterFirstGameRun_SetsUk_RemoveRestores(string langLine)
        {
            var w = Make();
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            Assert.Equal(TranslationInstaller.MenuNoIniText, inst.MenuMessage);         // подсказка в окне после установки
            Assert.False(File.Exists(MenuBackupFile(w)));

            var text = "Resolution=1280x720\t;3840x2160 1920x1080 1280x720\r\n" + langLine + "SkipLauncher=False\t\t;True False\r\n";
            var ini = WriteIni(w, text);                                                // игра запущена один раз
            var st = inst.Inspect();
            Assert.False(st.MenuRussian);
            Assert.Equal(MenuFix.Fixed, inst.EnsureMenuRussian(st));
            Assert.True(st.MenuRussian);                                                // состояние обновлено
            Assert.Equal("UK", MenuLanguage.Read(ini));
            Assert.True(File.Exists(MenuBackupFile(w)));                                // бэкап создан сейчас
            Assert.Equal(MenuFix.None, inst.EnsureMenuRussian(inst.Inspect()));         // второй раз — делать нечего

            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
            Assert.Equal(text, File.ReadAllText(ini));                                  // байт в байт как создала игра
            Assert.False(File.Exists(MenuBackupFile(w)));
        }

        /// <summary>Язык сбросили после установки (лаунчер Bandai, игрок): UK снова, бэкап — прежний, с первой установки.</summary>
        [Fact]
        public void Open_LanguageReset_SetsUk_KeepsExistingBackup()
        {
            var w = Make();
            var ini = WriteIni(w, ZeroIni.Replace("SystemLanguage=\t", "SystemLanguage=DE\t"));
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            Assert.Null(inst.MenuMessage);
            var bk0 = File.ReadAllBytes(MenuBackupFile(w));
            MenuLanguage.Write(ini, "");                                                // сбросили на US
            Assert.Equal(MenuFix.Fixed, inst.EnsureMenuRussian(inst.Inspect()));
            Assert.Equal("UK", MenuLanguage.Read(ini));
            Assert.Equal(bk0, File.ReadAllBytes(MenuBackupFile(w)));                    // бэкап не тронут
            inst.Remove(NoProgress, CancellationToken.None);
            Assert.Equal("DE", MenuLanguage.Read(ini));                                 // то, что было до первой установки
        }

        [Fact]
        public void Open_NotInstalled_LeavesIniAlone()
        {
            var w = Make();
            var ini = WriteIni(w, ZeroIni);
            var inst = w.Installer();
            var st = inst.Inspect();
            Assert.Equal(Overall.NotInstalled, st.Overall);
            Assert.Equal(MenuFix.None, inst.EnsureMenuRussian(st));
            Assert.Equal(ZeroIni, File.ReadAllText(ini));
            Assert.False(Directory.Exists(w.Backup) && File.Exists(MenuBackupFile(w)));
        }

        [Fact]
        public void Open_InstalledWithoutIni_DoesNotCreateFile_Hints()
        {
            var w = Make();
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            var st = inst.Inspect();
            Assert.Equal(MenuFix.NoIni, inst.EnsureMenuRussian(st));
            Assert.False(Directory.Exists(Path.Combine(w.Game, "settings")));
            Assert.False(File.Exists(MenuBackupFile(w)));
        }

        [Fact]
        public void Open_GameRunning_DoesNotWrite()
        {
            var w = Make();
            var inst = w.Installer();
            inst.Install(NoProgress, CancellationToken.None);
            var ini = WriteIni(w, ZeroIni);
            inst.IsGameRunning = () => true;
            Assert.Equal(MenuFix.GameRunning, inst.EnsureMenuRussian(inst.Inspect()));
            Assert.Equal(ZeroIni, File.ReadAllText(ini));
        }

        [Fact]
        public void PackFromZip_Works()
        {
            var w = Make();
            var zip = w.PackDir + ".zip";
            System.IO.Compression.ZipFile.CreateFromDirectory(w.PackDir, zip);
            var inst = new TranslationInstaller(RuPack.OpenPath(zip), w.Game, w.Backup) { IsGameRunning = () => false };
            inst.Install(NoProgress, CancellationToken.None);
            AssertInstalledContent(w);
            inst.Remove(NoProgress, CancellationToken.None);
            AssertOriginal(w);
        }
    }
}
