using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class ReleaseAsset
{
    public string name { get; set; }
    public string digest { get; set; }
    public long size { get; set; }
    public string browser_download_url { get; set; }
}

internal sealed class ReleaseInfo
{
    public string tag_name { get; set; }
    public bool draft { get; set; }
    public bool prerelease { get; set; }
    public ReleaseAsset[] assets { get; set; }
}

internal sealed class LauncherUpdate
{
    private const string AssetName = "IpLaunch.exe";
    private const int MaxAssetSize = 16 * 1024 * 1024;
    private const string StagePrefix = ".iplaunch-update-";
    internal const string ApplyArgument = "--apply-update";
    internal const string FinishArgument = "--finish-update";
    private const string WorkerName = "updater.exe";
    private const string DownloadName = "download.exe";
    private const string BackupName = "previous.exe";

    internal Version Version { get; private set; }
    internal Uri DownloadUrl { get; private set; }
    internal string Digest { get; private set; }
    internal long Size { get; private set; }

    internal static LauncherUpdate Check()
    {
        var url = new Uri("https://api.github.com/repos/" + BuildInfo.Repository + "/releases/latest");
        try
        {
            using (var response = Request(url))
            using (var stream = response.GetResponseStream())
            using (var reader = new StreamReader(stream))
            {
                var buffer = new char[1024 * 1024 + 1];
                int count = reader.ReadBlock(buffer, 0, buffer.Length);
                if (count == buffer.Length)
                    throw new IOException("Метаданные релиза слишком велики.");
                return ParseRelease(new String(buffer, 0, count), new Version(BuildInfo.Version));
            }
        }
        catch (WebException error)
        {
            var response = error.Response as HttpWebResponse;
            if (response != null)
                using (response)
                    if (response.StatusCode == HttpStatusCode.NotFound)
                        throw new IOException("В репозитории пока нет опубликованного стабильного релиза.", error);
            throw;
        }
    }

    internal static LauncherUpdate ParseRelease(string json, Version installed)
    {
        var release = new JavaScriptSerializer().Deserialize<ReleaseInfo>(json);
        if (release == null || release.draft || release.prerelease)
            return null;
        Version candidate;
        string tag = release.tag_name ?? "";
        if (!Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") ||
            !System.Version.TryParse(tag.Substring(1), out candidate))
            throw new IOException("Тег релиза должен иметь вид v1.2.3.");
        if (candidate <= installed)
            return null;

        var asset = (release.assets ?? new ReleaseAsset[0]).FirstOrDefault(item => item != null && item.name == AssetName);
        string expectedUrl = "https://github.com/" + BuildInfo.Repository + "/releases/download/" + tag + "/" + AssetName;
        if (asset == null || asset.size <= 0 || asset.size > MaxAssetSize ||
            !Regex.IsMatch(asset.digest ?? "", @"\Asha256:[0-9a-fA-F]{64}\z") ||
            !String.Equals(asset.browser_download_url, expectedUrl, StringComparison.OrdinalIgnoreCase))
            throw new IOException("В релизе отсутствует подходящий IpLaunch.exe с SHA-256.");

        return new LauncherUpdate
        {
            Version = candidate, DownloadUrl = new Uri(expectedUrl),
            Digest = asset.digest.Substring(7).ToLowerInvariant(), Size = asset.size
        };
    }

    internal void DownloadAndStartInstaller()
    {
        string executable = Application.ExecutablePath;
        string folder = Path.GetDirectoryName(executable);
        string stage = Path.Combine(folder, StagePrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string download = Path.Combine(stage, DownloadName);
            using (var response = Request(DownloadUrl))
            using (var input = response.GetResponseStream())
            using (var file = new FileStream(download, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[32768];
                int read;
                long total = 0;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    total += read;
                    if (total > Size)
                        throw new IOException("Размер скачанного файла превышает размер из релиза.");
                    file.Write(buffer, 0, read);
                }
                if (total != Size)
                    throw new IOException("Файл обновления скачан не полностью.");
            }
            VerifyDigest(download, Digest);
            var version = FileVersionInfo.GetVersionInfo(download);
            if (version.FileMajorPart != Version.Major || version.FileMinorPart != Version.Minor ||
                version.FileBuildPart != Version.Build || version.ProductName != "IpLaunch")
                throw new IOException("Версия или название скачанной программы не совпадает с релизом.");

            string worker = Path.Combine(stage, WorkerName);
            File.Copy(executable, worker);
            using (var current = Process.GetCurrentProcess())
                StartProcess(worker, ApplyArgument + " " + current.Id.ToString(CultureInfo.InvariantCulture)
                    + " \"" + Path.GetFileName(executable) + "\" " + Digest);
        }
        catch
        {
            RemoveStage(stage);
            throw;
        }
    }

    internal static void Apply(string[] args)
    {
        string stage = Path.GetDirectoryName(Application.ExecutablePath);
        if (args.Length != 4 || !IsStageName(Path.GetFileName(stage)) ||
            !String.Equals(Path.GetFileName(Application.ExecutablePath), WorkerName, StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(args[3], @"\A[0-9a-f]{64}\z") || !IsExeName(args[2]))
            return;
        int oldProcess;
        if (!Int32.TryParse(args[1], out oldProcess) || oldProcess <= 0)
            return;

        string target = Path.Combine(Path.GetDirectoryName(stage), args[2]);
        string download = Path.Combine(stage, DownloadName);
        string backup = Path.Combine(stage, BackupName);
        try
        {
            WaitForExit(oldProcess);
            VerifyDigest(download, args[3]);
            File.Replace(download, target, backup);
            try
            {
                using (var current = Process.GetCurrentProcess())
                    StartProcess(target, FinishArgument + " " + Path.GetFileName(stage) + " " + current.Id);
            }
            catch
            {
                File.Replace(backup, target, null);
                throw;
            }
        }
        catch (Exception error)
        {
            MessageBox.Show("Не удалось установить обновление." + Environment.NewLine + error.Message,
                            "IP-лаунчер", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    internal static bool Finish(string[] args)
    {
        int worker;
        if (args.Length != 3 || args[0] != FinishArgument || !IsStageName(args[1]) ||
            !Int32.TryParse(args[2], out worker) || worker <= 0)
            return false;
        string stage = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), args[1]);
        try
        {
            WaitForExit(worker);
            RemoveStage(stage);
        }
        catch (IOException) { }
        return true;
    }

    private static bool IsExeName(string name)
    {
        return name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
               !name.Contains(":") && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
               name.Length > 4;
    }

    private static bool IsStageName(string name)
    {
        return name != null && Regex.IsMatch(name, @"\A\.iplaunch-update-[0-9a-f]{32}\z");
    }

    private static void RemoveStage(string stage)
    {
        try
        {
            if (!Directory.Exists(stage) || (File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0)
                return;
            foreach (string name in new[] { DownloadName, WorkerName, BackupName })
                File.Delete(Path.Combine(stage, name));
            Directory.Delete(stage);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void StartProcess(string executable, string arguments)
    {
        using (Process.Start(new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)
        })) { }
    }

    private static void WaitForExit(int processId)
    {
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return; }
        using (process)
            if (!process.WaitForExit(15000))
                throw new IOException("Другой процесс IP-лаунчера ещё не завершился.");
    }

    internal static void VerifyDigest(string path, string expected)
    {
        using (var file = File.OpenRead(path))
        using (var sha = SHA256.Create())
        {
            string actual = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
            if (!String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Контрольная сумма SHA-256 не совпала. Обновление отменено.");
        }
    }

    private static HttpWebResponse Request(Uri url)
    {
        for (int hop = 0; hop < 5; hop++)
        {
            if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                (url.Host != "api.github.com" && url.Host != "github.com" &&
                 url.Host != "release-assets.githubusercontent.com" && url.Host != "objects.githubusercontent.com"))
                throw new IOException("Адрес обновления находится вне GitHub.");
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.AllowAutoRedirect = false;
            request.Timeout = 10000;
            request.ReadWriteTimeout = 10000;
            request.UserAgent = "IpLaunch/" + BuildInfo.Version;
            if (url.Host == "api.github.com")
                request.Accept = "application/vnd.github+json";
            var response = (HttpWebResponse)request.GetResponse();
            if (response.StatusCode == HttpStatusCode.OK)
                return response;
            using (response)
            {
                string redirect = response.Headers[HttpResponseHeader.Location];
                if ((int)response.StatusCode < 300 || (int)response.StatusCode > 399 ||
                    !Uri.TryCreate(url, redirect, out url))
                    throw new IOException("GitHub вернул неожиданный ответ.");
            }
        }
        throw new IOException("Слишком много перенаправлений GitHub.");
    }
}
