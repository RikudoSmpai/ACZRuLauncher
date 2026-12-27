using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ACZRuLauncher.Core.Arc;
using ACZRuLauncher.Core.Pack;

namespace ACZRuLauncher.Core
{
    public readonly struct InstallProgress
    {
        public InstallProgress(string status, double fraction) { Status = status; Fraction = fraction; }
        public string Status { get; }
        /// <summary>NaN — доля прежняя, сменился только текст.</summary>
        public double Fraction { get; }
    }

    /// <summary>Состояние одного архива (как в arcinstall.py: ORIGINAL / PATCHED / INTERRUPTED / UNKNOWN / MISSING).</summary>
    public enum ArcState
    {
        Missing,
        /// <summary>sha256 = оригинал из пакета.</summary>
        Original,
        /// <summary>Стоит наш перевод именно из этого пакета.</summary>
        Installed,
        /// <summary>Стоит наш перевод из другой сборки пакета (лаунчер обновился) — переставить.</summary>
        InstalledOther,
        /// <summary>Ни то ни другое, но откат областей из бэкапа даёт ровно оригинал (проверено без записи).</summary>
        Interrupted,
        /// <summary>Другая версия игры, другой мод или повреждение — не трогаем.</summary>
        Foreign,
    }

    public sealed class ArchiveStatus
    {
        public string Name = "";
        public string Path = "";
        public ArcState State;
        public string? Sha256;
        public long Size;
        public override string ToString() => $"{Name}: {State} ({Size} б, {Sha256})";
    }

    /// <summary>Итог починки языка меню (EnsureMenuRussian): None — делать нечего (перевод не наш или уже UK).</summary>
    public enum MenuFix { None, Fixed, NoIni, GameRunning, Failed }

    public enum Overall { NotInstalled, Installed, NeedsUpdate, NeedsRepair, Foreign, Missing }

    public sealed class InstallStatus
    {
        public List<ArchiveStatus> Archives = new List<ArchiveStatus>();
        /// <summary>Есть ли settings\setting.ini (его создаёт игра) и что в SystemLanguage (null — ключа нет).</summary>
        public bool MenuIniExists;
        public string? MenuLanguageValue;
        /// <summary>Модуль acz.exe (version.dll); null — в лаунчере его нет.</summary>
        public ModuleState? Module;
        /// <summary>Меню игры русское: SystemLanguage=UK (русский стоит на месте UK).</summary>
        public bool MenuRussian => MenuLanguage.IsRussian(MenuLanguageValue);
        public Overall Overall
        {
            get
            {
                if (Archives.Any(a => a.State == ArcState.Missing)) return Overall.Missing;
                if (Archives.Any(a => a.State == ArcState.Foreign)) return Overall.Foreign;
                if (Archives.All(a => a.State == ArcState.Original)) return Overall.NotInstalled;
                if (Archives.All(a => a.State == ArcState.Installed)) return Overall.Installed;
                if (Archives.Any(a => a.State == ArcState.Interrupted)) return Overall.NeedsRepair;
                if (Archives.All(a => a.State == ArcState.Installed || a.State == ArcState.InstalledOther)) return Overall.NeedsUpdate;
                return Overall.NeedsRepair;                          // часть стоит, часть нет
            }
        }
        public string Describe() => string.Join("; ", Archives.Select(a => a.ToString())) +
                                    "; меню: " + (!MenuIniExists ? "нет settings\\setting.ini" :
                                                  MenuLanguageValue == null ? "нет SystemLanguage" : "SystemLanguage=" + MenuLanguageValue) +
                                    "; модуль: " + (Module?.ToString() ?? "нет в сборке");
    }

    /// <summary>Что было в SystemLanguage до первой установки (settings\setting.ini) — вернуть при удалении.</summary>
    [DataContract]
    internal sealed class MenuBackup
    {
        [DataMember(Name = "had_key")] public bool HadKey;
        [DataMember(Name = "value")] public string Value = "";
        [DataMember(Name = "file_sha256")] public string FileSha256 = "";
        [DataMember(Name = "time")] public string Time = "";
    }

    [DataContract]
    internal sealed class BackupInfo
    {
        [DataMember(Name = "target")] public string Target = "";
        [DataMember(Name = "orig_size")] public long OrigSize;
        [DataMember(Name = "orig_sha256")] public string OrigSha256 = "";
        [DataMember(Name = "table_file_off")] public long TableFileOff;
        [DataMember(Name = "table_len")] public int TableLen;
        [DataMember(Name = "table_sha256")] public string TableSha256 = "";
        [DataMember(Name = "trailer_hex")] public string TrailerHex = "";
    }

    [DataContract]
    internal sealed class InstalledInfo
    {
        [DataMember(Name = "pack_id")] public string PackId = "";
        [DataMember(Name = "pack_version")] public string PackVersion = "";
        [DataMember(Name = "patched_size")] public long PatchedSize;
        [DataMember(Name = "patched_sha256")] public string PatchedSha256 = "";
        [DataMember(Name = "launcher")] public string Launcher = "";
        [DataMember(Name = "time")] public string Time = "";
    }

    /// <summary>
    /// Установка перевода в a.arc / d.arc. Логика — как apply_all.py / restore_all.py (arcinstall.py):
    /// сначала бэкап областей всех архивов, потом запись; проверка после каждой записи; если хоть что-то
    /// не так — все архивы пакета возвращаются к оригиналу («оба или ни одного»).
    /// Бэкап областей (таблица, 8 байт хвоста, исходная длина) лежит в %LOCALAPPDATA%\ACZRuLauncher\backup\…,
    /// не в папке игры: лаунчер пишет только в сами архивы.
    /// </summary>
    public sealed class TranslationInstaller
    {
        public const string GameProcessName = "acz";

        private readonly RuPack _pack;
        public string GameDir { get; }
        public string BackupDir { get; }
        /// <summary>Где лежат резервные копии для других папок игры: игру могли перенести. null — не искать.</summary>
        internal string? OtherBackups { get; set; }
        /// <summary>Проверка «игра запущена» (в тестах подменяется).</summary>
        public Func<bool> IsGameRunning { get; set; } = DefaultIsGameRunning;
        /// <summary>Модуль перевода строк acz.exe (version.dll рядом с игрой); null — не ставить.</summary>
        public ExeModule? Module { get; set; }
        /// <summary>Что сказать игроку про модуль после установки (чужой version.dll, античит); null — нечего.</summary>
        public string? ModuleMessage { get; private set; }
        internal Func<string, long> DiskFree { get; set; } = DefaultDiskFree;
        /// <summary>Запас места на диске.</summary>
        public const long Reserve = 16L << 20;
        /// <summary>Сколько места нужно на диске с данными лаунчера сверх самой резервной копии.</summary>
        internal const long DataReserve = 1L << 20;
        /// <summary>Только для тестов: вызывается после записи таблицы, до записи хвоста (имитация обрыва).</summary>
        internal Action<string>? AfterTableWritten { get; set; }

        public TranslationInstaller(RuPack pack, string gameDir, string? backupDir = null)
        {
            _pack = pack;
            GameDir = gameDir;
            BackupDir = backupDir ?? DefaultBackupDir(gameDir);
            OtherBackups = backupDir == null ? AppData.Backups : null;
        }

        public static string DefaultBackupDir(string gameDir)
        {
            var full = System.IO.Path.GetFullPath(gameDir).TrimEnd('\\', '/').ToLowerInvariant();
            var id = Hashing.Sha256(Encoding.UTF8.GetBytes(full)).Substring(0, 16);
            return System.IO.Path.Combine(AppData.Backups, id);
        }

        public static bool DefaultIsGameRunning()
        {
            try { return Process.GetProcessesByName(GameProcessName).Length > 0; } catch { return false; }
        }

        private IEnumerable<KeyValuePair<string, PackArchive>> PackArchives =>
            _pack.Manifest.Archives.OrderBy(k => k.Key, StringComparer.Ordinal);

        private string Target(string name) => System.IO.Path.Combine(GameDir, name);
        private string Bpath(string name, string what) => Bpath(BackupDir, name, what);
        private static string Bpath(string dir, string name, string what) => System.IO.Path.Combine(dir, name + "." + what);

        /// <summary>Записи о том, что стоит в архиве и что сейчас туда пишется (сумма известна заранее).</summary>
        private const string Installed = "installed.json", Next = "next.json";

        // ================================================================ состояние
        public Task<InstallStatus> InspectAsync(IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
            => Task.Run(() => Inspect(progress, ct), ct);

        public InstallStatus Inspect(IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
        {
            var st = new InstallStatus();
            var list = PackArchives.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var name = list[i].Key;
                int k = i;
                var p = progress == null ? null : new Progress<double>(f => progress.Report(new InstallProgress($"Проверяю {name}…", (k + f) / list.Count)));
                st.Archives.Add(InspectOne(name, list[i].Value, p));
            }
            try
            {
                st.MenuIniExists = File.Exists(MenuIni);
                st.MenuLanguageValue = MenuLanguage.Read(MenuIni);
            }
            catch (Exception ex) { Log("язык меню: не прочитать settings\\setting.ini: " + ex.Message); }
            try { if (Module != null) st.Module = Module.Inspect(GameDir, BackupDir, _pack.Manifest.Features); }
            catch (Exception ex) { Log("модуль: не проверить: " + ex.Message); }
            return st;
        }

        private ArchiveStatus InspectOne(string name, PackArchive spec, IProgress<double>? progress)
        {
            var path = Target(name);
            var s = new ArchiveStatus { Name = name, Path = path };
            if (!File.Exists(path)) { s.State = ArcState.Missing; return s; }
            var scan = ShaCache.Get(path, progress);
            s.Sha256 = scan.Sha256; s.Size = scan.Size;
            if (scan.Size == spec.OrigSize && scan.Sha256 == spec.OrigSha256) { s.State = ArcState.Original; return s; }
            // своя папка данных первой; дальше — на случай, если игру перенесли или скопировали вместе с переводом
            string? any = null;
            foreach (var dir in new[] { BackupDir }.Concat(OtherDirs()))
            {
                if (LoadBackup(dir, name, spec) == null) continue;
                any ??= dir;
                // next — запись дошла до конца, а отметить это не успели
                foreach (var what in new[] { Installed, Next })
                {
                    var inst = Load<InstalledInfo>(Bpath(dir, name, what));
                    if (inst == null || inst.PatchedSha256 != scan.Sha256 || inst.PatchedSize != scan.Size) continue;
                    if (!Adopt(dir, name, what)) break;
                    s.State = inst.PackId == _pack.Id ? ArcState.Installed : ArcState.InstalledOther;
                    return s;
                }
            }
            // у одного и того же оригинала копия всегда одинакова, поэтому хватает любой
            if (any != null && !IsWholeForeign(path, scan, spec) && ShaIfRolledBack(path, LoadBackup(any, name, spec)!, any) == spec.OrigSha256 && Adopt(any, name, null))
            {
                s.State = ArcState.Interrupted;
                return s;
            }
            s.State = ArcState.Foreign;
            return s;
        }

        /// <summary>Архив целый, а записи о нём у нас нет: это чужой мод, дописанный в конец так же, как наш перевод. У оборванной записи
        /// контрольная сумма архива не сходится. Исключение — целый архив, устроенный в точности как наш: так выглядит установка
        /// лаунчера 1.0.2, у которого питание отключили до записи о ней. Своих будущих сумм 1.0.2 заранее не записывал.</summary>
        private static bool IsWholeForeign(string path, Hashing.ScanResult scan, PackArchive spec)
        {
            try
            {
                using var arc = new AczArchive(path);
                if (scan.ChecksumCalc != arc.ChecksumStored()) return false;
                var ours = new HashSet<string>(spec.Files.Select(f => f.Path), StringComparer.Ordinal);
                long at = spec.OrigSize - AczArchive.Hdr - AczArchive.Trail;
                var added = arc.Entries.Where(e => e.Offset >= at).ToList();
                if (!ours.SetEquals(added.Select(e => e.Name))) return true;
                foreach (var e in added)                                          // файлы пакета подряд, в порядке таблицы, и больше ничего
                {
                    if (e.Offset != at) return true;
                    at += e.Stored;
                }
                return arc.BodyLength - at > 3;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is EndOfStreamException || ex is OverflowException) { return false; }      // таблица или хвост недописаны
        }

        private IEnumerable<string> OtherDirs()
        {
            try
            {
                return OtherBackups == null || !Directory.Exists(OtherBackups) ? Enumerable.Empty<string>()
                    : Directory.GetDirectories(OtherBackups).Where(d => !string.Equals(d, BackupDir, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return Enumerable.Empty<string>(); }
        }

        /// <summary>Игру перенесли: резервная копия лежит в данных прежней папки. Переписать её в данные этой, вместе с прежним
        /// языком меню и списком своих модулей. record — запись, по которой узнан файл. Файлы игры здесь не меняются.</summary>
        private bool Adopt(string from, string name, string? record)
        {
            if (from == BackupDir) { if (record == Next) Promote(name); return true; }
            try
            {
                var bk = Load<BackupInfo>(Bpath(from, name, "backup.json"))!;
                var was = bk.Target;
                bk.Target = Target(name);
                foreach (var what in new[] { "table.bin", "trailer.bin" }) SafeFile.Write(Bpath(name, what), File.ReadAllBytes(Bpath(from, name, what)));
                Save(Bpath(name, "backup.json"), bk);
                foreach (var f in new[] { MenuBackupName, ExeModule.RecordName })
                {
                    string src = System.IO.Path.Combine(from, f), dst = System.IO.Path.Combine(BackupDir, f);
                    if (File.Exists(src) && !File.Exists(dst)) SafeFile.Write(dst, File.ReadAllBytes(src));
                }
                if (record != null) SafeFile.Write(Bpath(name, Installed), File.ReadAllBytes(Bpath(from, name, record)));
                Log($"{name}: перевод ставил этот лаунчер в другую папку, резервная копия взята из {from}");
                // игру именно перенесли, а не скопировали: записи уходят вместе с ней. Иначе она вернётся в прежнюю папку, и лаунчер
                // поверит старым — например, вернёт язык меню, который был там когда-то
                if (was.Length > 0 && !File.Exists(was) && Directory.Exists(System.IO.Path.GetPathRoot(was)))
                    foreach (var f in new[] { MenuBackupName, ExeModule.RecordName, name + "." + Installed, name + "." + Next }) TryDelete(System.IO.Path.Combine(from, f));
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log($"{name}: резервную копию не перенести: {ex.Message}"); return false; }
        }

        /// <summary>Бэкап областей годен: файлы есть, sha таблицы и длина хвоста совпадают с записанными, оригинал тот же.</summary>
        private BackupInfo? LoadBackup(string name, PackArchive spec) => LoadBackup(BackupDir, name, spec);

        private static BackupInfo? LoadBackup(string dir, string name, PackArchive spec)
        {
            var bk = Load<BackupInfo>(Bpath(dir, name, "backup.json"));
            if (bk == null || bk.OrigSha256 != spec.OrigSha256 || bk.OrigSize != spec.OrigSize) return null;
            try
            {
                var table = File.ReadAllBytes(Bpath(dir, name, "table.bin"));
                var trailer = File.ReadAllBytes(Bpath(dir, name, "trailer.bin"));
                if (table.Length != bk.TableLen || Hashing.Sha256(table) != bk.TableSha256) return null;
                if (Hashing.Hex(trailer) != bk.TrailerHex || trailer.Length != AczArchive.Trail) return null;
                return bk;
            }
            catch { return null; }
        }

        /// <summary>«Пишется» → «стоит». Не вышло — не беда: next.json узнаётся так же. Места на диске переименование не требует.</summary>
        private void Promote(string name)
        {
            try { SafeFile.Move(Bpath(name, Next), Bpath(name, Installed)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log($"{name}: запись об установке осталась в {Next}: {ex.Message}"); }
        }

        /// <summary>sha256, который был бы у файла после отката областей, — без записи (sha_if_rolled_back из apply_a.py).
        /// Равен оригиналу — откат гарантированно вернёт оригинал, в том числе после оборванной установки.</summary>
        private static string? ShaIfRolledBack(string path, BackupInfo bk, string dir)
        {
            byte[] table, trailer;
            try
            {
                table = File.ReadAllBytes(Bpath(dir, System.IO.Path.GetFileName(path), "table.bin"));
                trailer = File.ReadAllBytes(Bpath(dir, System.IO.Path.GetFileName(path), "trailer.bin"));
            }
            catch { return null; }
            return table.Length != bk.TableLen ? null : ShaWith(path, bk.TableFileOff, table, bk.OrigSize - AczArchive.Trail, trailer);
        }

        /// <summary>sha256 файла, у которого другая таблица, а с позиции end — другой конец. null — файл короче.</summary>
        private static string? ShaWith(string path, long t0, byte[] table, long end, byte[] tail)
        {
            long t1 = t0 + table.Length;
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            if (f.Length < end) return null;
            using var h = Hashing.NewSha256();
            var buf = new byte[1 << 22];
            bool Feed(long n)
            {
                while (n > 0)
                {
                    int r = f.Read(buf, 0, (int)Math.Min(buf.Length, n));
                    if (r <= 0) return false;
                    h.TransformBlock(buf, 0, r, null, 0); n -= r;
                }
                return true;
            }
            if (!Feed(t0)) return null;
            h.TransformBlock(table, 0, table.Length, null, 0);
            f.Seek(t1, SeekOrigin.Begin);
            if (!Feed(end - t1)) return null;
            h.TransformFinalBlock(tail, 0, tail.Length);
            return Hashing.Hex(h.Hash);
        }

        // ================================================================ установка
        public Task InstallAsync(IProgress<InstallProgress> progress, CancellationToken ct) => Task.Run(() => Install(progress, ct), ct);

        public void Install(IProgress<InstallProgress> progress, CancellationToken ct) => GameLock.Run(GameDir, () => DoInstall(progress, ct));

        private void DoInstall(IProgress<InstallProgress> progress, CancellationToken ct)
        {
            EnsureGameClosed();
            Log($"установка: пакет {_pack.Manifest.Version} ({_pack.Id.Substring(0, 12)}), игра {GameDir}");
            progress.Report(new InstallProgress("Проверяю файлы игры…", 0));
            var st = Inspect(Scale(progress, 0, 0.25), ct);
            Log("состояние: " + st.Describe());
            ThrowIfNotInstallable(st);
            if (st.Overall == Overall.Installed)
            {
                Log("уже установлено");
                InstallMenu(fresh: false);
                InstallModule();
                progress.Report(new InstallProgress("Готово", 1));
                return;
            }

            // 1. оборванную установку убираем сразу: игра с ней может не запуститься. Целый прежний перевод пока стоит:
            //    не хватит места или пакет не подойдёт — игрок останется с ним, а не без перевода
            var old = st.Archives.Where(a => a.State != ArcState.Original).Select(a => a.Name).ToList();
            void RestoreOld()
            {
                foreach (var name in old)
                {
                    progress.Report(new InstallProgress($"Возвращаю оригинал {name}…", 0.6));
                    RestoreOne(name, Spec(name), progress);
                }
                old.Clear();
            }
            bool broken = st.Archives.Any(a => a.State == ArcState.Interrupted);
            if (broken) RestoreOld();
            ct.ThrowIfCancellationRequested();

            // 2. новые файлы — в памяти, до первого байта записи; каждый сверяется с пакетом
            var patches = new List<(string Name, ArcPatch Patch, PackArchive Spec)>();
            var list = PackArchives.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                var name = list[i].Key;
                var p = Prepare(name, list[i].Value, Scale(progress, 0.25 + 0.35 * i / list.Count, 0.25 + 0.35 * (i + 1) / list.Count), ct);
                patches.Add((name, p, list[i].Value));
            }

            // 3. место на диске с игрой и на диске с данными лаунчера
            string Kept() => old.Count > 0 ? " Прежний перевод остался на месте." : broken ? " Оборванная установка убрана, перевода в игре сейчас нет." : "";
            long need = Math.Max(0, patches.Sum(p => p.Patch.PatchedSize - new FileInfo(Target(p.Name)).Length)) + Reserve;
            long free = DiskFree(GameDir);
            if (free >= 0 && free < need)
                throw new DiskSpaceException($"Мало места на диске с игрой: свободно {free >> 20} МБ, нужно {need >> 20} МБ." + Kept());
            var copies = patches.Where(p => !BackupFits(p.Name, p.Spec, p.Patch)).ToList();
            need = DataReserve + copies.Sum(p => (long)p.Patch.TableOld.Length);
            free = DiskFree(BackupDir);
            if (free >= 0 && free < need)
                throw new DiskSpaceException($"Мало места на диске {System.IO.Path.GetPathRoot(BackupDir)?.TrimEnd('\\')} с данными лаунчера: " +
                                             $"свободно {free >> 20} МБ, нужно {(need + (1 << 20) - 1) >> 20} МБ." + Kept());

            // 4. права на запись, бэкап областей всех архивов и суммы того, что запишем, — до первого изменения.
            //    «Только чтение» у файлов раздачи снимаем сами; если запись всё равно запрещена — понятная ошибка
            //    здесь, пока архивы не тронуты (24.11: иначе ложное «вернуть оригинал не удалось» про целые файлы).
            EnsureGameClosed();
            foreach (var p in patches) EnsureWritable(p.Name, progress);
            // годная резервная копия (обновление) не переписывается: она одна и та же, пока игра прежняя
            var shas = new Dictionary<string, string>();
            try
            {
                foreach (var p in copies) WriteBackup(p.Name, p.Spec, p.Patch);
                foreach (var p in patches) shas[p.Name] = WriteNext(p.Name, p.Patch);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new InstallException($"Не удалось записать данные лаунчера в {BackupDir}: {ex.Message.TrimEnd('.')}." + (Kept().Length > 0 ? Kept() : " Файлы игры не тронуты."), ex);
            }
            Log("бэкап областей: " + BackupDir);
            RestoreOld();

            // 5. запись и проверка; при любой ошибке — к оригиналу те архивы, до которых дошла запись
            var touched = new List<string>();
            try
            {
                for (int i = 0; i < patches.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (name, patch, spec) = patches[i];
                    var sub = Scale(progress, 0.6 + 0.4 * i / patches.Count, 0.6 + 0.4 * (i + 1) / patches.Count);
                    sub.Report(new InstallProgress($"Записываю {name}…", 0));
                    touched.Add(name);
                    WritePatch(name, patch, sub);
                    var sha = Verify(name, patch, spec, sub);
                    if (sha != shas[name]) throw new InvalidDataException($"{name}: после записи сумма не та, что должна быть");
                    Promote(name);
                    Log($"{name}: установлено, {patch.Replaced.Count} файлов, {patch.OrigSize} → {patch.PatchedSize} б, sha256 {sha}");
                }
            }
            catch (Exception ex)
            {
                Log($"ОШИБКА установки: {ex.Message}; откат");
                var failed = new List<string>();
                foreach (var p in patches)
                {
                    if (!touched.Contains(p.Name)) continue;                         // запись до него не дошла
                    if (IsOriginal(p.Name, p.Spec)) { Log($"{p.Name}: не изменён — откат не нужен"); continue; }
                    try { RestoreOne(p.Name, p.Spec, progress); }
                    catch (Exception rex) { failed.Add(p.Name); Log($"{p.Name}: откат не удался: {rex.Message}"); }
                }
                var why = ex is OperationCanceledException ? "Установка отменена" : "Установка не удалась: " + Friendly(ex);
                if (failed.Count == 0) throw new InstallException(why + ". Файлы игры возвращены к оригиналу.", ex);
                throw new InstallException(why + $". Вернуть оригинал {string.Join(", ", failed)} не удалось. Закройте другие программы и нажмите «Исправить». " +
                                           "Не поможет — Steam → Свойства игры → Установленные файлы → «Проверить целостность файлов».", ex);
            }
            // 6. русское меню и модуль acz.exe — только когда оба архива стоят и проверены
            InstallMenu(fresh: st.Overall == Overall.NotInstalled);
            InstallModule();
            progress.Report(new InstallProgress("Готово", 1));
        }

        // ================================================================ язык меню (settings\setting.ini)
        private string MenuIni => MenuLanguage.IniPath(GameDir);
        private const string MenuBackupName = "setting.ini.backup.json";
        private string MenuBackupPath => System.IO.Path.Combine(BackupDir, MenuBackupName);

        /// <summary>Что сказать игроку про язык меню после установки (setting.ini ещё нет); null — нечего.</summary>
        public string? MenuMessage { get; private set; }

        /// <summary>Перевод стоит, а settings\setting.ini ещё нет (игру ни разу не запускали) — текст для окна.</summary>
        public const string MenuNoIniText = "Чтобы меню было русским: запустите игру один раз, закройте и снова откройте лаунчер.";
        /// <summary>Лаунчер при открытии нашёл язык меню не UK и включил UK — текст для окна.</summary>
        public const string MenuFixedText = "Язык меню игры был английским — включил русский (UK).";
        /// <summary>То же, но игра запущена: писать setting.ini под ней нельзя (игра перепишет его при выходе).</summary>
        public const string MenuGameRunningText = "Меню игры сейчас английское. Закройте игру и снова откройте лаунчер — он включит русский (UK).";

        /// <summary>
        /// Починка при открытии: перевод наш (Installed / NeedsUpdate), а SystemLanguage не UK — первый запуск игры
        /// создал setting.ini с пустым языком (= US), или язык сбросил лаунчер Bandai / сам игрок. Ставит UK тем же
        /// путём, что установка; бэкап прежнего значения создаётся, только если его ещё нет. Перевод не наш — None,
        /// файл не трогается. Нет setting.ini — NoIni, файл не создаётся. <paramref name="st"/> обновляется.
        /// </summary>
        public MenuFix EnsureMenuRussian(InstallStatus st)
        {
            if (st.Overall != Overall.Installed && st.Overall != Overall.NeedsUpdate) return MenuFix.None;
            if (!st.MenuIniExists) return MenuFix.NoIni;
            if (st.MenuRussian) return MenuFix.None;
            if (IsGameRunning()) { Log("язык меню: не UK, но игра запущена — не трогаю"); return MenuFix.GameRunning; }
            Log("язык меню при открытии: SystemLanguage " + (st.MenuLanguageValue == null ? "(нет ключа)" : "'" + st.MenuLanguageValue + "'") +
                ", перевод стоит — включаю UK");
            var r = MenuFix.None;
            if (!GameLock.Try(GameDir, () => r = SetMenuRussian())) return MenuFix.None;      // другое окно ставит или снимает перевод
            try { st.MenuIniExists = File.Exists(MenuIni); st.MenuLanguageValue = MenuLanguage.Read(MenuIni); } catch { }
            return r == MenuFix.Fixed && st.MenuRussian ? MenuFix.Fixed : r == MenuFix.Fixed ? MenuFix.Failed : r;
        }

        /// <summary>Русское меню: SystemLanguage=UK. Прежнее значение — в бэкап, если его там ещё нет (при обновлении
        /// и переустановке бэкап хранит то, что было до первой установки). Ошибка здесь установку не отменяет:
        /// архивы уже стоят, а меню видно в состоянии (MenuRussian).
        /// fresh — перевода перед этим не было. Тогда бэкап, если он есть, остался от прошлой жизни этой папки (игру унесли или
        /// удалили вместе с переводом), и верить ему можно, только пока в файле всё ещё наш UK.</summary>
        private MenuFix SetMenuRussian(bool fresh = false)
        {
            try
            {
                if (!File.Exists(MenuIni)) { Log("язык меню: нет settings\\setting.ini — меню английское, пока игру не запустят один раз"); return MenuFix.NoIni; }
                var cur = MenuLanguage.Read(MenuIni);
                if (Load<MenuBackup>(MenuBackupPath) == null || fresh && !MenuLanguage.IsRussian(cur))
                {
                    Directory.CreateDirectory(BackupDir);
                    Save(MenuBackupPath, new MenuBackup
                    {
                        HadKey = cur != null, Value = cur ?? "", FileSha256 = Hashing.Sha256(File.ReadAllBytes(MenuIni)),
                        Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    });
                    Log($"язык меню: бэкап прежнего значения — {(cur == null ? "без ключа" : "'" + cur + "'")}");
                }
                if (MenuLanguage.IsRussian(cur)) { Log("язык меню: SystemLanguage уже UK"); return MenuFix.None; }
                MenuLanguage.Write(MenuIni, MenuLanguage.Russian);
                Log($"язык меню: SystemLanguage {(cur == null ? "(нет ключа)" : "'" + cur + "'")} → UK");
                return MenuFix.Fixed;
            }
            catch (Exception ex) { Log("язык меню: поставить UK не удалось: " + ex.Message); return MenuFix.Failed; }
        }

        /// <summary>Шаг установки: UK в setting.ini; нет файла — подсказка в MenuMessage.</summary>
        private void InstallMenu(bool fresh)
        {
            MenuMessage = SetMenuRussian(fresh) == MenuFix.NoIni ? MenuNoIniText : null;
        }

        /// <summary>Вернуть SystemLanguage, если его ставил лаунчер и игрок его потом не менял. Бэкап после этого удаляется.</summary>
        private void RestoreMenu()
        {
            var bk = Load<MenuBackup>(MenuBackupPath);
            if (bk == null) return;
            try
            {
                var cur = MenuLanguage.Read(MenuIni);
                if (!File.Exists(MenuIni)) Log("язык меню: settings\\setting.ini пропал — возвращать некуда");
                else if (!MenuLanguage.IsRussian(cur)) Log($"язык меню: сейчас '{cur}', не UK лаунчера — не трогаю");
                else if (bk.HadKey && MenuLanguage.IsRussian(bk.Value)) Log("язык меню: UK стоял и до установки — оставляю");
                else
                {
                    if (bk.HadKey) MenuLanguage.Write(MenuIni, bk.Value); else MenuLanguage.RemoveKey(MenuIni);
                    var same = Hashing.Sha256(File.ReadAllBytes(MenuIni)) == bk.FileSha256;
                    Log($"язык меню: возвращено {(bk.HadKey ? "SystemLanguage='" + bk.Value + "'" : "без ключа")}" +
                        (same ? ", файл байт в байт как до установки" : " (остальные строки файла с тех пор менялись)"));
                }
                TryDelete(MenuBackupPath);
            }
            catch (Exception ex) { Log("язык меню: вернуть не удалось: " + ex.Message); }
        }

        /// <summary>Модуль acz.exe: ставится после архивов. Не встал (чужой version.dll, античит, ошибка записи) —
        /// перевод всё равно стоит; игроку — понятный текст в ModuleMessage.</summary>
        private void InstallModule()
        {
            ModuleMessage = null;
            if (Module == null) return;
            try
            {
                EnsureGameClosed();
                Module.Install(GameDir, BackupDir, _pack.Manifest.Features, Log, out var msg);
                ModuleMessage = msg;
            }
            catch (Exception ex)
            {
                Log("модуль: поставить не удалось: " + ex.Message);
                ModuleMessage = "Русские надписи из acz.exe не поставлены: " + ex.Message + " Остальной перевод установлен.";
            }
        }

        private void RemoveModule()
        {
            if (Module == null) return;
            try { Module.Remove(GameDir, BackupDir, Log); }
            catch (Exception ex) { Log("модуль: удалить не удалось: " + ex.Message); throw new InstallException("Не удалось удалить " + ExeModule.FileName + ": " + ex.Message, ex); }
        }

        private PackArchive Spec(string name) => _pack.Manifest.Archives[name];

        private static void ThrowIfNotInstallable(InstallStatus st)
        {
            var miss = st.Archives.Where(a => a.State == ArcState.Missing).Select(a => a.Name).ToList();
            if (miss.Count > 0) throw new InstallException($"В папке игры нет {string.Join(" и ", miss)}.");
            var foreign = st.Archives.Where(a => a.State == ArcState.Foreign).Select(a => a.Name).ToList();
            if (foreign.Count > 0) throw new InstallException(ForeignText(foreign));
        }

        public static string ForeignText(IEnumerable<string> names) =>
            $"{string.Join(" и ", names)} не совпадает с оригиналом Steam-версии: другая версия игры, другой мод или файл повреждён. " +
            "Лаунчер его не трогает. Верните оригинал: Steam → Свойства игры → Установленные файлы → «Проверить целостность файлов», затем повторите.";

        /// <summary>Исходный архив. Если в файле ещё стоит прежний перевод — он же с таблицей, хвостом и длиной из резервной копии.</summary>
        private AczArchive OpenOriginal(string name, PackArchive spec)
        {
            var path = Target(name);
            if (IsOriginal(name, spec)) return new AczArchive(path);
            var bk = LoadBackup(name, spec) ?? throw new InstallException(NoBackupText(name));
            return new AczArchive(path, bk.OrigSize, (bk.TableFileOff, File.ReadAllBytes(Bpath(name, "table.bin"))),
                                  (bk.OrigSize - AczArchive.Trail, File.ReadAllBytes(Bpath(name, "trailer.bin"))));
        }

        private static string NoBackupText(string name) =>
            $"Нет бэкапа для {name} — вернуть оригинал может только Steam: Свойства игры → Установленные файлы → «Проверить целостность файлов».";

        /// <summary>Новые файлы одного архива: исходник из архива игрока + дельта из пакета; каждая проверка — по sha256.</summary>
        private ArcPatch Prepare(string name, PackArchive spec, IProgress<InstallProgress> progress, CancellationToken ct)
        {
            using var arc = OpenOriginal(name, spec);
            var repl = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            for (int i = 0; i < spec.Files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var f = spec.Files[i];
                if (i % 8 == 0) progress.Report(new InstallProgress($"Готовлю перевод ({name})…", (double)i / Math.Max(1, spec.Files.Count)));
                if (!arc.Contains(f.Path)) throw new InvalidDataException($"{name}: в архиве нет {f.Path}");
                repl[f.Path] = BuildFile(arc, f, _pack);
            }
            progress.Report(new InstallProgress($"Готовлю перевод ({name})…", 1));
            return ArcPatch.Build(arc, repl);
        }

        internal static byte[] BuildFile(AczArchive arc, PackFile f, RuPack pack)
        {
            var src = arc.Extract(f.Path);
            if (f.SrcSize.HasValue && src.Length != f.SrcSize.Value) throw new InvalidDataException($"{f.Path}: исходный файл другого размера");
            if (Hashing.Sha256(src) != f.SrcSha256) throw new InvalidDataException($"{f.Path}: исходный файл не совпадает с ожидаемым");
            var delta = pack.ReadAll(f.Delta);
            if (f.DeltaSize.HasValue && delta.Length != f.DeltaSize.Value) throw new InvalidDataException($"{f.Path}: дельта в пакете повреждена (размер)");
            if (f.DeltaSha256 != null && Hashing.Sha256(delta) != f.DeltaSha256) throw new InvalidDataException($"{f.Path}: дельта в пакете повреждена (sha256)");
            if (!f.IsPng)
            {
                var basis = src;
                if (f.SrcExtra != null && f.SrcExtra.Count > 0)
                {
                    // источник COPY = файл игрока + доп. файлы того же архива подряд (Уточнения к acz-ru-pack/1)
                    var ms = new MemoryStream();
                    ms.Write(src, 0, src.Length);
                    foreach (var x in f.SrcExtra)
                    {
                        if (!arc.Contains(x.Path)) throw new InvalidDataException($"{f.Path}: в архиве нет доп. исходника {x.Path}");
                        var d = arc.Extract(x.Path);
                        if ((x.Size.HasValue && d.Length != x.Size.Value) || Hashing.Sha256(d) != x.Sha256)
                            throw new InvalidDataException($"{f.Path}: доп. исходник {x.Path} не совпадает с ожидаемым");
                        ms.Write(d, 0, d.Length);
                    }
                    basis = ms.ToArray();
                }
                var o = AcdDelta.Apply(basis, delta);
                if (f.OutSize.HasValue && o.Length != f.OutSize.Value) throw new InvalidDataException($"{f.Path}: результат другого размера");
                if (Hashing.Sha256(o) != f.OutSha256) throw new InvalidDataException($"{f.Path}: результат не совпадает с пакетом (sha256)");
                return o;
            }
            var png = PngPixels.Decode(src);
            var pi = f.Png!;
            if (png.Width != pi.Width || png.Height != pi.Height || png.ColorType != pi.ColorType || png.BitDepth != pi.BitDepth)
                throw new InvalidDataException($"{f.Path}: картинка другого формата");
            if (Hashing.Sha256(png.Raw) != f.RawSrcSha256) throw new InvalidDataException($"{f.Path}: пиксели исходной картинки не совпадают");
            var raw = AcdDelta.Apply(png.Raw, delta);
            if (f.RawSize.HasValue && raw.Length != f.RawSize.Value) throw new InvalidDataException($"{f.Path}: пикселей результата не столько, сколько в пакете");
            if (Hashing.Sha256(raw) != f.RawOutSha256) throw new InvalidDataException($"{f.Path}: пиксели результата не совпадают с пакетом");
            return png.Encode(raw);
        }

        /// <summary>В данных лаунчера уже лежит резервная копия ровно этого оригинала.</summary>
        private bool BackupFits(string name, PackArchive spec, ArcPatch p)
        {
            var bk = LoadBackup(name, spec);
            return bk != null && bk.TableFileOff == p.TableFileOffset && bk.TableSha256 == Hashing.Sha256(p.TableOld) && bk.TrailerHex == Hashing.Hex(p.TrailerOld);
        }

        /// <summary>Каким станет архив — в данные лаунчера, пока он ещё прежний: отключат питание сразу после записи, и файл всё равно
        /// узнаётся как наш. Прежняя запись installed.json остаётся, пока стоит прежний перевод.</summary>
        private string WriteNext(string name, ArcPatch p)
        {
            var sha = ShaWith(Target(name), p.TableFileOffset, p.TableNew, p.TailFileOffset, p.TailNew) ?? throw new InvalidDataException($"{name}: файл короче, чем должен быть");
            Save(Bpath(name, Next), new InstalledInfo
            {
                PackId = _pack.Id, PackVersion = _pack.Manifest.Version, PatchedSize = p.PatchedSize, PatchedSha256 = sha,
                Launcher = Updates.CurrentVersion.ToString(), Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            });
            return sha;
        }

        private void WriteBackup(string name, PackArchive spec, ArcPatch p)
        {
            byte[] table, trailer;
            using (var f = new FileStream(Target(name), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                table = ReadAt(f, p.TableFileOffset, p.TableOld.Length);
                trailer = ReadAt(f, spec.OrigSize - AczArchive.Trail, AczArchive.Trail);
            }
            if (!table.SequenceEqual(p.TableOld) || !trailer.SequenceEqual(p.TrailerOld))
                throw new InstallException($"{name} изменился во время подготовки — повторите.");
            SafeFile.Write(Bpath(name, "table.bin"), table);
            SafeFile.Write(Bpath(name, "trailer.bin"), trailer);
            var bk = new BackupInfo
            {
                Target = Target(name), OrigSize = spec.OrigSize, OrigSha256 = spec.OrigSha256, TableFileOff = p.TableFileOffset,
                TableLen = table.Length, TableSha256 = Hashing.Sha256(table), TrailerHex = Hashing.Hex(trailer),
            };
            Save(Bpath(name, "backup.json"), bk);
            if (LoadBackup(name, spec) == null) throw new InstallException("Не удалось записать бэкап в " + BackupDir);
        }

        private void WritePatch(string name, ArcPatch p, IProgress<InstallProgress> progress)
        {
            using var f = OpenForWrite(Target(name), progress);
            f.Seek(p.TableFileOffset, SeekOrigin.Begin);
            f.Write(p.TableNew, 0, p.TableNew.Length);
            f.Flush(true);
            AfterTableWritten?.Invoke(name);
            f.Seek(p.TailFileOffset, SeekOrigin.Begin);
            f.Write(p.TailNew, 0, p.TailNew.Length);
            f.SetLength(p.PatchedSize);
            f.Flush(true);
        }

        /// <summary>Проверка после записи: размер, контрольная сумма архива (пересчёт по всему телу = записанной),
        /// таблица = ожидаемой, каждый новый файл читается обратно и совпадает с out_sha256 / raw_out_sha256.</summary>
        private string Verify(string name, ArcPatch p, PackArchive spec, IProgress<InstallProgress> progress)
        {
            var path = Target(name);
            progress.Report(new InstallProgress($"Проверяю {name}…", 0.1));
            var scan = Hashing.Scan(path, new Progress<double>(f => progress.Report(new InstallProgress($"Проверяю {name}…", 0.1 + 0.7 * f))));
            if (scan.Size != p.PatchedSize) throw new InvalidDataException($"{name}: размер {scan.Size}, ждали {p.PatchedSize}");
            using (var arc = new AczArchive(path))
            {
                if (scan.ChecksumCalc != arc.ChecksumStored() || arc.ChecksumStored() != p.Checksum)
                    throw new InvalidDataException($"{name}: контрольная сумма архива не сходится");
                if (arc.Count != p.NewEntries.Length) throw new InvalidDataException($"{name}: число записей изменилось");
                for (int i = 0; i < arc.Count; i++)
                {
                    var e = arc.Entries[i]; var want = p.NewEntries[i];
                    if (e.Name != want.Name || e.Offset != want.Offset || e.Raw != want.Raw || e.Stored != want.Stored)
                        throw new InvalidDataException($"{name}: запись {e.Name} не та");
                }
                foreach (var f in spec.Files)
                {
                    var d = arc.Extract(f.Path);
                    var ok = f.IsPng ? Hashing.Sha256(PngPixels.Decode(d).Raw) == f.RawOutSha256 : Hashing.Sha256(d) == f.OutSha256;
                    if (!ok) throw new InvalidDataException($"{name}: {f.Path} прочитан обратно не таким");
                }
            }
            ShaCache.Put(path, scan);
            progress.Report(new InstallProgress($"Проверяю {name}…", 1));
            return scan.Sha256;
        }

        // ================================================================ удаление
        public Task RemoveAsync(IProgress<InstallProgress> progress, CancellationToken ct) => Task.Run(() => Remove(progress, ct), ct);

        /// <summary>Вернуть оригинал всех архивов пакета. Чужой архив не трогаем.</summary>
        public void Remove(IProgress<InstallProgress> progress, CancellationToken ct) => GameLock.Run(GameDir, () => DoRemove(progress, ct));

        private void DoRemove(IProgress<InstallProgress> progress, CancellationToken ct)
        {
            EnsureGameClosed();
            Log("удаление перевода: " + GameDir);
            RemoveModule();
            var st = Inspect(Scale(progress, 0, 0.5), ct);
            Log("состояние: " + st.Describe());
            var foreign = st.Archives.Where(a => a.State == ArcState.Foreign).Select(a => a.Name).ToList();
            var todo = st.Archives.Where(a => a.State == ArcState.Installed || a.State == ArcState.InstalledOther || a.State == ArcState.Interrupted).ToList();
            for (int i = 0; i < todo.Count; i++)
            {
                progress.Report(new InstallProgress($"Возвращаю оригинал {todo[i].Name}…", 0.5 + 0.5 * i / todo.Count));
                RestoreOne(todo[i].Name, Spec(todo[i].Name), progress);
            }
            RestoreMenu();
            if (foreign.Count > 0) throw new InstallException(ForeignText(foreign));
            progress.Report(new InstallProgress("Готово", 1));
        }

        /// <summary>Откат областей одного архива с проверкой «без записи» и после записи. Бросает, если оригинал не получился.</summary>
        private void RestoreOne(string name, PackArchive spec, IProgress<InstallProgress> progress)
        {
            var path = Target(name);
            var bk = LoadBackup(name, spec) ?? throw new InstallException(NoBackupText(name));
            if (ShaIfRolledBack(path, bk, BackupDir) != spec.OrigSha256)
                throw new InstallException($"{name}: откат не даст оригинал (файл изменён не нами). " +
                                           "Steam → Свойства игры → Установленные файлы → «Проверить целостность файлов».");
            EnsureGameClosed();
            ClearReadOnly(path);
            var table = File.ReadAllBytes(Bpath(name, "table.bin"));
            var trailer = File.ReadAllBytes(Bpath(name, "trailer.bin"));
            using (var f = OpenForWrite(path, progress))
            {
                f.Seek(bk.TableFileOff, SeekOrigin.Begin);
                f.Write(table, 0, table.Length);
                f.SetLength(bk.OrigSize);
                f.Seek(bk.OrigSize - AczArchive.Trail, SeekOrigin.Begin);
                f.Write(trailer, 0, trailer.Length);
                f.Flush(true);
            }
            ShaCache.Forget(path);
            var sha = ShaCache.Get(path, null).Sha256;
            if (sha != spec.OrigSha256) throw new InstallException($"{name}: после отката sha256 {sha} не равен оригиналу.");
            TryDelete(Bpath(name, Installed));
            Log($"{name}: оригинал возвращён, sha256 {sha}");
        }

        // ================================================================ утилиты
        private void EnsureGameClosed()
        {
            if (!IsGameRunning()) return;
            Log("отказ: игра запущена");
            throw new InstallException("Игра запущена — закройте Ace Combat Zero и повторите.");
        }

        /// <summary>Перед записью: снять «только чтение» (у файлов раздачи торрента он бывает) и проверить, что архив
        /// открывается на запись. Бросает понятный InstallException — до бэкапа, архивы не тронуты.</summary>
        private void EnsureWritable(string name, IProgress<InstallProgress> progress)
        {
            var path = Target(name);
            ClearReadOnly(path);
            using (OpenForWrite(path, progress)) { }
        }

        private static void ClearReadOnly(string path)
        {
            try
            {
                var a = File.GetAttributes(path);
                if ((a & FileAttributes.ReadOnly) == 0) return;
                File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
                Log($"{System.IO.Path.GetFileName(path)}: снят атрибут «только чтение»");
            }
            catch (Exception ex) { Log($"{System.IO.Path.GetFileName(path)}: снять «только чтение» не удалось: {ex.Message}"); }
        }

        /// <summary>Архив по-прежнему оригинал: размер и sha256 (кэш по размеру и времени — после неудачной записи дёшево).</summary>
        private bool IsOriginal(string name, PackArchive spec)
        {
            var path = Target(name);
            try { return new FileInfo(path).Length == spec.OrigSize && ShaCache.Get(path, null).Sha256 == spec.OrigSha256; }
            catch { return false; }
        }

        private static FileStream OpenForWrite(string path, IProgress<InstallProgress> progress)
        {
            try { return BusyFile.Open(path, () => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 16), progress); }
            catch (UnauthorizedAccessException ex)
            {
                throw new InstallException($"Нет прав на запись в {System.IO.Path.GetFileName(path)}. Снимите «только чтение» или запустите лаунчер от имени администратора. ({ex.Message})", ex);
            }
            catch (IOException ex)
            {
                throw new InstallException($"{System.IO.Path.GetFileName(path)} занят другой программой (игра запущена?). Закройте её и повторите. ({ex.Message})", ex);
            }
        }

        private static string Friendly(Exception ex) => ex is InstallException ? ex.Message : ex.Message;

        private static byte[] ReadAt(Stream f, long off, int n)
        {
            var b = new byte[n];
            f.Seek(off, SeekOrigin.Begin);
            int got = 0;
            while (got < n) { int r = f.Read(b, got, n - got); if (r <= 0) throw new EndOfStreamException(); got += r; }
            return b;
        }

        internal static long DefaultDiskFree(string dir)
        {
            try { return new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(dir))!).AvailableFreeSpace; } catch { return -1; }
        }

        private static IProgress<InstallProgress> Scale(IProgress<InstallProgress> p, double from, double to)
            => new SyncProgress<InstallProgress>(x => p.Report(new InstallProgress(x.Status, from + (to - from) * x.Fraction)));

        private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

        private static T? Load<T>(string path) where T : class
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var f = File.OpenRead(path);
                return new DataContractJsonSerializer(typeof(T)).ReadObject(f) as T;
            }
            catch { return null; }
        }

        private static void Save<T>(string path, T obj) => SafeFile.WriteJson(path, obj);

        private static void Log(string s) => InstallLog.Write(s);
    }

    /// <summary>Ошибка с понятным текстом для окна.</summary>
    public class InstallException : Exception
    {
        public InstallException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>Не хватает места на диске. Остальное ставить тоже не стоит.</summary>
    public sealed class DiskSpaceException : InstallException
    {
        public DiskSpaceException(string message) : base(message) { }
    }

    /// <summary>IProgress без SynchronizationContext — пересчёт долей в том же потоке.</summary>
    internal sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _a;
        public SyncProgress(Action<T> a) { _a = a; }
        public void Report(T value) => _a(value);
    }

    /// <summary>sha256 архивов по (путь, длина, время записи): a.arc — 480 МБ, второй раз не считаем.</summary>
    public static class ShaCache
    {
        private static readonly Dictionary<string, (long Len, DateTime Mtime, Hashing.ScanResult Scan)> Map =
            new Dictionary<string, (long, DateTime, Hashing.ScanResult)>(StringComparer.OrdinalIgnoreCase);

        public static Hashing.ScanResult Get(string path, IProgress<double>? progress)
        {
            var fi = new FileInfo(path);
            lock (Map)
                if (Map.TryGetValue(path, out var c) && c.Len == fi.Length && c.Mtime == fi.LastWriteTimeUtc) return c.Scan;
            var scan = Hashing.Scan(path, progress);
            Put(path, scan);
            return scan;
        }

        public static void Put(string path, Hashing.ScanResult scan)
        {
            var fi = new FileInfo(path);
            lock (Map) Map[path] = (fi.Length, fi.LastWriteTimeUtc, scan);
        }

        public static void Forget(string path) { lock (Map) Map.Remove(path); }
    }

    /// <summary>Лог установки: %LOCALAPPDATA%\ACZRuLauncher\install.log, при 2 МБ уходит в install.prev.log.</summary>
    public static class InstallLog
    {
        public static string Path => System.IO.Path.Combine(AppData.Root, "install.log");

        private static readonly object Gate = new object();

        public static void Write(string line)
        {
            try
            {
                lock (Gate)
                {
                    var p = Path;
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
                    if (File.Exists(p) && new FileInfo(p).Length > 2 * 1024 * 1024)
                    {
                        var prev = System.IO.Path.ChangeExtension(p, ".prev.log");
                        try { if (File.Exists(prev)) File.Delete(prev); File.Move(p, prev); } catch { }
                    }
                    File.AppendAllText(p, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}\n");
                }
            }
            catch { /* лог не должен ломать установку */ }
        }
    }
}
