using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace UsbChecker;

/// <summary>GitHub 上的一个新版本。Sha256 由 GitHub 在上传时算好。</summary>
internal sealed record Release(Version Version, string PageUrl, string ZipUrl, long Size, string Sha256);

/// <summary>
/// 软件内更新。新版本直接从 GitHub Releases 取，不需要自己的服务器。
/// 只发一个普通的查询请求，不带任何用户或设备信息。
/// </summary>
internal static class Updater
{
#if STORE
    /// <summary>微软商店版由商店负责更新，程序自己不联网。</summary>
    public static bool Enabled => false;
#else
    public static bool Enabled => true;
#endif

    const string Repository = "Qikasang/usb-checker";
    const string Api = "https://api.github.com/repos/" + Repository + "/releases/latest";
    const string Downloads = "https://github.com/" + Repository + "/releases/download/";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases/latest";

    /// <summary>更新后启动新版时带上这个参数和旧进程号，新版等旧版退出后再开始。</summary>
    public const string Argument = "--updated";

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("UsbChecker"); // GitHub 要求必须有
        return http;
    }

    public static Version Current { get; } = Normalize(typeof(Updater).Assembly.GetName().Version!);

    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <returns>比现在新的版本；已经是最新时返回 null。</returns>
    /// <exception cref="HttpRequestException">连不上 GitHub。</exception>
    /// <exception cref="InvalidDataException">看不懂 GitHub 的回答。</exception>
    public static async Task<Release?> CheckAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        return Parse(await Http.GetStringAsync(Api, timeout.Token).ConfigureAwait(false), Current);
    }

    internal static Release? Parse(string json, Version current)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!Version.TryParse(root.GetProperty("tag_name").GetString()?.TrimStart('v'), out var v)) throw new InvalidDataException("tag_name");
            v = Normalize(v);
            if (v <= current) return null;

            string name = $"UsbChecker-Windows-{v}.zip";
            var zip = root.GetProperty("assets").EnumerateArray().FirstOrDefault(a => a.GetProperty("name").GetString() == name);
            if (zip.ValueKind != JsonValueKind.Object) throw new InvalidDataException(name);
            string url = zip.GetProperty("browser_download_url").GetString() ?? "", digest = zip.GetProperty("digest").GetString() ?? "";
            if (!url.StartsWith(Downloads, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("browser_download_url");
            if (!digest.StartsWith("sha256:") || digest.Length != 7 + 64) throw new InvalidDataException("digest");
            return new Release(v, ReleasesPage, url, zip.GetProperty("size").GetInt64(), digest[7..]);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    /// <summary>下载新版，核对大小和校验值，解压到现在的 exe 旁边。</summary>
    /// <returns>解压出来的新 exe 的路径。</returns>
    public static async Task<string> DownloadAsync(Release release, string exe, IProgress<double> progress, CancellationToken cancel)
    {
        string zip = exe + ".download", fresh = exe + ".new";
        try
        {
            using (var reply = await Http.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
            {
                reply.EnsureSuccessStatusCode();
                await using var from = await reply.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
                await using var to = File.Create(zip);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long done = 0;
                while (true)
                {
                    using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    stalled.CancelAfter(TimeSpan.FromSeconds(30)); // 总时间不限，但 30 秒一点都没收到就算断了
                    int n;
                    try { n = await from.ReadAsync(buffer, stalled.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new HttpRequestException("timeout"); }
                    if (n == 0) break;
                    done += n;
                    if (done > release.Size) throw new InvalidDataException("size");
                    hash.AppendData(buffer, 0, n);
                    await to.WriteAsync(buffer.AsMemory(0, n), cancel).ConfigureAwait(false);
                    progress.Report((double)done / release.Size);
                }
                if (done != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("sha256");
            }
            using (var archive = ZipFile.OpenRead(zip))
                (archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".exe")) ?? throw new InvalidDataException(".exe")).ExtractToFile(fresh, true);
            return fresh;
        }
        catch { TryDelete(fresh); throw; }
        finally { TryDelete(zip); }
    }

    /// <summary>文件名里带着现在的版本号时，换成新版本号；用户自己起的名字不动，快捷方式才不会失效。</summary>
    internal static string TargetFor(string exe, Version version)
    {
        string target = Path.Combine(Path.GetDirectoryName(exe) ?? "", Path.GetFileName(exe).Replace(Current.ToString(), version.ToString()));
        return File.Exists(target) ? exe : target;
    }

    /// <summary>
    /// 把新 exe 换上并启动。正在运行的 exe 不能覆盖，但可以改名，所以旧的先改名让开，由新版启动后删掉。
    /// 换完后旧版要马上退出：单文件程序用到还没加载的组件时，会回原来的文件里找。
    /// </summary>
    /// <exception cref="IOException">没换成，旧版仍在原处。</exception>
    public static void Install(string fresh, string exe, Version version)
    {
        string target = TargetFor(exe, version), old = target + ".old"; // 新版启动后按自己的名字找旧文件
        var start = new ProcessStartInfo(target) { UseShellExecute = false, ArgumentList = { Argument, Environment.ProcessId.ToString() } };
        File.Delete(old);
        File.Move(exe, old);
        try
        {
            File.Move(fresh, target);
            using var started = Process.Start(start);
        }
        catch (Exception ex)
        {
            TryDelete(target);
            File.Move(old, exe);
            throw new IOException(ex.Message, ex);
        }
    }

    /// <summary>新版启动时调用：等旧版退出，再删掉它留下的文件。</summary>
    public static void FinishInstall(string[] args)
    {
        int i = Array.IndexOf(args, Argument);
        if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int id))
            try { using var old = Process.GetProcessById(id); old.WaitForExit(15000); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { } // 已经退出了
        if (Environment.ProcessPath is { } exe)
            _ = Task.Run(async () =>
            {
                // 杀毒软件可能还在扫描，删不掉就过一会儿再试，还不行留到下次启动
                for (int n = 0; n < 5 && File.Exists(exe + ".old") && !TryDelete(exe + ".old"); n++) await Task.Delay(2000);
            });
    }

    static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
