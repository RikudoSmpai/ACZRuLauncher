using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ACZRuLauncher.Core
{
    /// <summary>Ассет релиза GitHub (нам нужны ACZRuLauncher.exe и ACZRuLauncher.exe.sha256).</summary>
    [DataContract]
    public sealed class ReleaseAsset
    {
        [DataMember(Name = "name")] public string Name = "";
        [DataMember(Name = "browser_download_url")] public string Url = "";
        [DataMember(Name = "size")] public long Size;
    }

    /// <summary>Релиз из GET /repos/{owner}/{repo}/releases — только нужные поля, остальное игнорируется.</summary>
    [DataContract]
    public sealed class ReleaseInfo
    {
        [DataMember(Name = "tag_name")] public string Tag = "";
        [DataMember(Name = "name")] public string Name = "";
        [DataMember(Name = "html_url")] public string HtmlUrl = "";
        [DataMember(Name = "body")] public string Body = "";
        [DataMember(Name = "prerelease")] public bool Prerelease;
        [DataMember(Name = "draft")] public bool Draft;
        [DataMember(Name = "assets")] public List<ReleaseAsset> Assets = new List<ReleaseAsset>();

        public Version? Version => Updates.ParseVersion(Tag);
        public ReleaseAsset? Exe => Find(Updates.ExeAssetName);
        public ReleaseAsset? ExeSha => Find(Updates.ExeAssetName + ".sha256");

        private ReleaseAsset? Find(string name)
        {
            foreach (var a in Assets)
                if (string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)) return a;
            return null;
        }
    }

    /// <summary>
    /// Клиент релизов GitHub: проверка версии, скачивание, sha256. Сеть только здесь и только по запросу.
    /// Свой репозиторий ACZ (с 23.11 отдельно от лаунчера Project Wingman); теги acz-vX.Y.Z.
    /// Берём список релизов и оставляем только acz-v* — так надёжнее «latest» (черновики пакетов и прочее не мешают).
    /// </summary>
    public static class Updates
    {
        public const string Owner = "RikudoSmpai";
        public const string Repo = "ACZRuLauncher";
        public const string TagPrefix = "acz-v";
        public const string ExeAssetName = "ACZRuLauncher.exe";
        public static string RepoUrl => $"https://github.com/{Owner}/{Repo}";
        public static string ReleasesPageUrl => $"https://github.com/{Owner}/{Repo}/releases";
        public static string ReleasesApiUrl => $"https://api.github.com/repos/{Owner}/{Repo}/releases?per_page=50";

        public static Version CurrentVersion
        {
            get
            {
                var v = typeof(Updates).Assembly.GetName().Version ?? new Version(0, 0, 0);
                return Normalize(v);
            }
        }

        /// <summary>Версия из тега acz-vX.Y.Z; любой другой тег (в т.ч. vX.Y.Z у PW) — null.</summary>
        public static Version? ParseVersion(string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;
            var t = tag!.Trim();
            if (!t.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            t = t.Substring(TagPrefix.Length);
            var cut = t.IndexOfAny(new[] { '-', '+', ' ' });
            if (cut > 0) t = t.Substring(0, cut);
            return Version.TryParse(t, out var v) ? Normalize(v) : null;
        }

        public static Version Normalize(Version v) => new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));

        private static HttpClient MakeClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate });
            c.DefaultRequestHeaders.UserAgent.ParseAdd($"ACZRuLauncher/{CurrentVersion}");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            c.Timeout = TimeSpan.FromSeconds(60);        // до заголовков ответа; за телом файла следит DownloadAsync
            return c;
        }

        /// <summary>Самый новый релиз ACZ (тег acz-v*, не черновик, не пре-релиз, с exe). null — таких нет.
        /// apiUrl для тестов: файл/URL со списком релизов (массив) или с одним релизом (объект).</summary>
        public static async Task<ReleaseInfo?> FetchLatestAsync(string? apiUrl, CancellationToken ct)
        {
            return PickLatest(ParseReleases(await FetchTextAsync(apiUrl ?? ReleasesApiUrl, ct).ConfigureAwait(false)));
        }

        public static List<ReleaseInfo> ParseReleases(string json)
        {
            var t = json.TrimStart();
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
            List<ReleaseInfo> list;
            if (t.StartsWith("["))
                list = (List<ReleaseInfo>?)new DataContractJsonSerializer(typeof(List<ReleaseInfo>)).ReadObject(ms) ?? new List<ReleaseInfo>();
            else
            {
                var one = (ReleaseInfo?)new DataContractJsonSerializer(typeof(ReleaseInfo)).ReadObject(ms);
                list = one == null ? new List<ReleaseInfo>() : new List<ReleaseInfo> { one };
            }
            foreach (var r in list) if (r.Assets == null) r.Assets = new List<ReleaseAsset>();
            return list;
        }

        public static ReleaseInfo? PickLatest(IEnumerable<ReleaseInfo> releases)
        {
            ReleaseInfo? best = null;
            foreach (var r in releases)
            {
                if (r.Draft || r.Prerelease || r.Version == null || r.Exe == null) continue;
                if (best == null || r.Version > best.Version) best = r;
            }
            return best;
        }

        /// <summary>Небольшой текст (список релизов, sha256): не дольше 20 секунд.</summary>
        public static async Task<string> FetchTextAsync(string url, CancellationToken ct)
        {
            using var client = MakeClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var resp = await client.GetAsync(url, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        /// <summary>Скачать новый exe и сверить размер и sha256. Возвращает путь к готовому файлу; не вышло или отменили —
        /// недокачанное удалено. Долгое (сумма, диск) идёт в потоке вызвавшего: окно зовёт из фона.</summary>
        public static async Task<string> DownloadVerifiedAsync(ReleaseInfo release, string currentExe, IProgress<InstallProgress> progress,
                                                               CancellationToken ct, int stallMs = StallMs)
        {
            var exe = release.Exe ?? throw new UpdateException("в релизе нет " + ExeAssetName);
            var sha = release.ExeSha ?? throw new UpdateException("в релизе нет " + ExeAssetName + ".sha256");
            SelfUpdate.CleanStaging();                                            // прошлые попытки занимают место
            SelfUpdate.EnsureRoom(exe.Size, currentExe);
            var expected = ParseShaText(await FetchTextAsync(sha.Url, ct).ConfigureAwait(false));
            var staged = Path.Combine(SelfUpdate.StagingDir, $"ACZRuLauncher-{release.Version}.exe");
            try
            {
                var load = new SyncProgress<double>(x => progress.Report(new InstallProgress($"Скачиваю версию {release.Version}…", x)));
                await DownloadAsync(exe.Url, staged, exe.Size, load, ct, stallMs).ConfigureAwait(false);
                progress.Report(new InstallProgress("Сверяю контрольную сумму…", 1));
                if (exe.Size > 0 && new FileInfo(staged).Length != exe.Size) throw new UpdateException("размер скачанного файла не совпадает.");
                if (expected == null || expected != Sha256File(staged)) throw new UpdateException("sha256 не совпадает с опубликованным.");
                ct.ThrowIfCancellationRequested();
                return staged;
            }
            catch { SelfUpdate.CleanStaging(); throw; }
        }

        /// <summary>Столько ждём следующий кусок файла, прежде чем решить, что связь пропала.</summary>
        public const int StallMs = 60000;
        private const string LostText = "загрузка прервалась. Проверьте интернет и повторите.";

        /// <summary>Скачивание в dest через .part с прогрессом 0..1 (по Content-Length или expectedSize).
        /// Чтение сети в .NET Framework не слушает отмену и может ждать вечно, поэтому ждём его не дольше stallMs и бросаем сами.</summary>
        public static async Task DownloadAsync(string url, string dest, long expectedSize, IProgress<double> progress, CancellationToken ct, int stallMs = StallMs)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var tmp = dest + ".part";
            using (var client = MakeClient())
            using (var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? expectedSize;
                using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                var buf = new byte[1 << 18];
                long done = 0; int n;
                var sw = Stopwatch.StartNew();
                while ((n = await ReadAsync(src, buf, stallMs, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                    done += n;
                    if (sw.ElapsedMilliseconds > 60) { progress.Report(total > 0 ? (double)done / total : 0); sw.Restart(); }
                }
                if (total > 0 && done < total) throw new UpdateException(LostText);
                SafeFile.Flush(dst);
            }
            SafeFile.Move(tmp, dest);
            progress.Report(1);
        }

        private static async Task<int> ReadAsync(Stream src, byte[] buf, int stallMs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var read = src.ReadAsync(buf, 0, buf.Length);
            using (var timer = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var first = await Task.WhenAny(read, Task.Delay(stallMs, timer.Token)).ConfigureAwait(false);
                timer.Cancel();
                if (first != read)
                {
                    _ = read.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // брошенное чтение упадёт само, молча
                    ct.ThrowIfCancellationRequested();
                    throw new UpdateException(LostText);
                }
            }
            try { return await read.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException || ex is WebException || ex is ObjectDisposedException)
            {
                InstallLog.Write("загрузка обновления: " + ex.Message);
                throw new UpdateException(LostText, ex);
            }
        }

        public static string Sha256File(string path) => Hashing.Sha256File(path);

        /// <summary>Из текста вида "&lt;hex&gt;  ACZRuLauncher.exe" (формат sha256sum) достаёт хэш.</summary>
        public static string? ParseShaText(string text)
        {
            foreach (var tok in text.Split(new[] { ' ', '\t', '\r', '\n', '*' }, StringSplitOptions.RemoveEmptyEntries))
                if (tok.Length == 64 && IsHex(tok)) return tok.ToLowerInvariant();
            return null;
        }

        private static bool IsHex(string s)
        {
            foreach (var c in s) if (!Uri.IsHexDigit(c)) return false;
            return true;
        }
    }

    /// <summary>Обновление не вышло; текст продолжает фразу «Обновление не удалось: …».</summary>
    public sealed class UpdateException : Exception
    {
        public UpdateException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>Подмена собственного exe: работающий файл нельзя перезаписать, но можно переименовать.</summary>
    public static class SelfUpdate
    {
        public const string OldSuffix = ".old";
        public const string NewSuffix = ".new";
        /// <summary>Ключ нового exe: «меня только что подменили, прежний лежит здесь». Его же передаёт лаунчер 1.0.2.</summary>
        public const string UpdatedFromArg = "--updated-from";
        /// <summary>Имя события, которым новый exe сообщает прежнему, что открылся. 1.0.2 этого ключа не передаёт и не ждёт.</summary>
        public const string StartedArg = "--started";
        /// <summary>Сколько прежний exe ждёт новый: антивирус может долго проверять большой файл.</summary>
        public const int StartMs = 120000;
        /// <summary>Запас сверх размера exe: рядом распаковываются библиотеки окна.</summary>
        private const long Reserve = 48L << 20;

        public static string StagingDir => Path.Combine(AppData.Root, "update");
        internal static Func<string, long> DiskFree { get; set; } = TranslationInstaller.DefaultDiskFree;

        /// <summary>Убрать скачанное раньше: и готовое, и недокачанное.</summary>
        public static void CleanStaging()
        {
            try
            {
                if (!Directory.Exists(StagingDir)) return;
                foreach (var f in Directory.GetFiles(StagingDir, "ACZRuLauncher-*"))
                    try { File.Delete(f); } catch { /* занят — уберётся в другой раз */ }
            }
            catch { }
        }

        private static string Disk(string path) => Path.GetPathRoot(Path.GetFullPath(path)).ToUpperInvariant();

        /// <summary>До закачки: можно ли писать рядом с лаунчером и хватит ли места в папке загрузки и рядом с ним.
        /// Диск один — места нужно на один файл: он там переносится, а не копируется.</summary>
        public static void EnsureRoom(long size, string currentExe)
        {
            using (new FileStream(currentExe + NewSuffix, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            if (size <= 0) return;                                                // размер неизвестен
            foreach (var disk in new[] { StagingDir, currentExe }.Select(Disk).Distinct())
            {
                long free = DiskFree(disk), need = size + Reserve;
                if (free >= 0 && free < need) throw new UpdateException($"мало места на диске {disk.TrimEnd('\\')} Свободно {free >> 20} МБ, нужно {need >> 20} МБ.");
            }
        }

        /// <summary>staged → рядом с exe как .new; current → .old; .new → current; запуск нового. Сама подмена — два переименования
        /// на одном диске. Новый exe должен сообщить, что открылся; промолчал, упал или не запустился — прежний возвращается на
        /// место. После удачи вызвавший закрывается. Может идти минуты: окно зовёт из фона.
        /// Питание могут отключить в любой миг, поэтому прежний exe уходит с места, только когда новый целиком на диске.</summary>
        public static void SwapAndStart(string currentExe, string stagedExe, string extraArgs, int waitMs = StartMs)
        {
            // пока идёт подмена, другое окно не убирает .old и .new
            if (!GameLock.Try(currentExe, () => DoSwap(currentExe, stagedExe, extraArgs, waitMs))) throw new UpdateException(OtherWindowText);
        }

        private const string OtherWindowText = "открыто ещё одно окно лаунчера. Закройте его и повторите.";

        private static void DoSwap(string currentExe, string stagedExe, string extraArgs, int waitMs)
        {
            var old = currentExe + OldSuffix;
            var fresh = currentExe + NewSuffix;
            try
            {
                Delete(fresh);
                SafeFile.Move(stagedExe, fresh);                                  // другой диск — это копия, и её тоже надо сбросить
                Retry(10000, () => SafeFile.Flush(fresh));
                try { Retry(3000, () => Delete(old)); }
                catch (Exception ex) { throw new UpdateException(OtherWindowText, ex); }
                SafeFile.Move(currentExe, old);
                try { Retry(3000, () => SafeFile.Move(fresh, currentExe)); }
                catch { Restore(currentExe); throw; }
            }
            catch { TryDelete(fresh); throw; }
            finally { TryDelete(stagedExe); }

            InstallLog.Write("лаунчер обновлён, запускаю новый");
            var problem = StartAndWait(currentExe, $"{UpdatedFromArg} \"{old}\"", extraArgs, waitMs);
            if (problem == null) return;
            InstallLog.Write("новый лаунчер не запустился: " + problem);
            Restore(currentExe);
            InstallLog.Write("прежний лаунчер возвращён");
            throw new UpdateException("новая версия не запустилась, возможно, её остановил антивирус. Прежняя на месте и работает.");
        }

        /// <summary>null — новый exe открылся; иначе — что случилось, для журнала.</summary>
        private static string? StartAndWait(string exe, string args, string extraArgs, int waitMs)
        {
            var name = @"Local\ACZRuLauncher.started." + Guid.NewGuid().ToString("N");
            using var started = new EventWaitHandle(false, EventResetMode.ManualReset, name);
            args += $" {StartedArg} {name}" + (string.IsNullOrEmpty(extraArgs) ? "" : " " + extraArgs);
            Process p;
            try { p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) })!; }
            catch (Exception ex) { return ex.Message; }
            using (p)
            {
                for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < waitMs;)
                {
                    if (started.WaitOne(200)) return null;
                    if (p.HasExited) return started.WaitOne(0) ? null : "сразу закрылся, код " + p.ExitCode;
                }
                try { p.Kill(); p.WaitForExit(5000); } catch { /* уже закрылся */ }
                return "не открылся за " + waitMs / 1000 + " с";
            }
        }

        /// <summary>Прежний exe обратно на место нового. Нового может уже не быть: антивирус унёс его в карантин.</summary>
        internal static void Restore(string currentExe)
        {
            var old = currentExe + OldSuffix;
            if (!File.Exists(old)) return;
            try
            {
                Retry(10000, () =>
                {
                    Delete(currentExe);
                    SafeFile.Move(old, currentExe);
                });
            }
            catch (Exception ex)
            {
                InstallLog.Write("прежний лаунчер не вернулся на место: " + ex.Message);
                throw new UpdateException($"новая версия не запустилась. Прежняя лежит рядом: {Path.GetFileName(old)}. Уберите из имени «{OldSuffix}» и запустите её.", ex);
            }
        }

        /// <summary>Новый exe сообщает прежнему, что открылся: тот закрывается, а не возвращает себя.</summary>
        public static void ReportStarted(string? eventName)
        {
            if (string.IsNullOrEmpty(eventName)) return;
            try { if (EventWaitHandle.TryOpenExisting(eventName!, out var e)) using (e) e.Set(); }
            catch (Exception ex) { InstallLog.Write("не сообщил о запуске: " + ex.Message); }
        }

        private static string WorkedPath => Path.Combine(AppData.Root, "worked.txt");

        /// <summary>Один и тот же файл лаунчера на одном и том же месте.</summary>
        private static string Identity(string exe)
        {
            var f = new FileInfo(exe);
            return $"{f.FullName.ToLowerInvariant()}|{f.Length}|{f.LastWriteTimeUtc.Ticks}";
        }

        /// <summary>Этот exe нормально отработал: в следующий запуск прежний можно удалить. Нет прежнего — запоминать нечего.</summary>
        public static void MarkWorked(string exe)
        {
            try { if (File.Exists(exe + OldSuffix)) SafeFile.Write(WorkedPath, Encoding.UTF8.GetBytes(Identity(exe))); }
            catch (Exception ex) { InstallLog.Write("не отметил удачный запуск: " + ex.Message); }
        }

        /// <summary>Отработал ли этот exe хоть раз раньше.</summary>
        public static bool WorkedBefore(string exe)
        {
            try { return File.Exists(WorkedPath) && File.ReadAllText(WorkedPath) == Identity(exe); } catch { return false; }
        }

        /// <summary>Уборка при запуске: недокачанное, .new от оборванной подмены и прежний exe, если этот уже отработал раньше.
        /// Идёт подмена из другого окна — не мешаем ей, уберём в другой раз.</summary>
        public static void CleanupAtStart(string exe, bool workedBefore) => GameLock.Try(exe, () =>
        {
            foreach (var p in workedBefore ? new[] { exe + NewSuffix, exe + OldSuffix } : new[] { exe + NewSuffix })
                try { Retry(3000, () => Delete(p)); }
                catch (Exception ex) { InstallLog.Write($"{Path.GetFileName(p)} не удалён: {ex.Message}"); }
            CleanStaging();
        });

        /// <summary>Файл бывает занят недолго: закрывается прежний лаунчер, смотрит антивирус.</summary>
        private static void Retry(int patienceMs, Action action)
        {
            for (var sw = Stopwatch.StartNew(); ;)
            {
                try { action(); return; }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && sw.ElapsedMilliseconds < patienceMs) { Thread.Sleep(200); }
            }
        }

        /// <summary>Удалить и с атрибутом «только чтение»: он переходит к .old от exe, который его носил.</summary>
        private static void Delete(string p)
        {
            var f = new FileInfo(p);
            if (!f.Exists) return;
            if (f.IsReadOnly) f.IsReadOnly = false;
            f.Delete();
        }

        private static void TryDelete(string p) { try { Delete(p); } catch { } }
    }
}
