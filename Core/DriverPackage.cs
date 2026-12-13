using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using HHelper.Config;

namespace HHelper.Core;

/// <summary>后台送来的进度: 说明文字与已完成的字节数。</summary>
public sealed record DriverProgress(string Text, long Done, long Total);

/// <summary>下载并校验过的驱动包, 安装程序已经通过签名校验。</summary>
public sealed record DriverPackage(DriverUpdate Update, string Installer, bool NeedReboot, long Size);

/// <summary>取包、校验、解出安装程序。</summary>
public static class DriverDownload
{
    private const int MaxDescriptionBytes = 4 << 20;

    /// <summary>解开后的总量上限。安装器内部的数据已经压缩过, 外层几乎压不动; 超出压缩包的这么多倍说明拿到的不是预期的东西。</summary>
    private static long UnpackedLimit(long zipSize) => Math.Max(256L << 20, zipSize * 8);

    /// <summary>连续这么久收不到数据就当作连接挂了。</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>各项的包放在 %LocalAppData%\H-Helper\drivers\ 下, 目录名是“编号_版本”。校验过的包留着, 下次不重复下载。</summary>
    public static string FolderFor(DriverUpdate update) =>
        Path.Combine(AppConfig.Folder, "drivers", $"{update.Offer.Id}_{new string(update.Offer.Version.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)).ToArray())}");

    /// <summary>
    /// 取下这一项的描述文件与包, 核对大小与哈希, 解出安装程序并校验它的签名。
    /// 中断后重新调用会从断点继续; 校验不过时抛出异常并说明下一步。
    /// </summary>
    public static async Task<DriverPackage> FetchAsync(DriverUpdate update, IProgress<DriverProgress>? progress = null, CancellationToken token = default)
    {
        var folder = FolderFor(update);
        Directory.CreateDirectory(folder);
        var list = XDocument.Parse(await DownloadTextAsync(new Uri(update.Offer.BaseUri, "filelist.xml"), update.Offer.ReserveHost, token).ConfigureAwait(false));
        var changelog = await DownloadTextAsync(new Uri(update.Offer.BaseUri, "changelog.xml"), update.Offer.ReserveHost, token).ConfigureAwait(false);

        // 应答里给的 size 不是 update.zip 的大小, 校验的依据只有 filelist.xml
        var entry = list.Descendants("file").FirstOrDefault(item => Child(item, "spath") == "update.zip");
        if (entry is null || Child(entry, "sha256").Length == 0 || !long.TryParse(Child(entry, "size"), out var expectedSize) || expectedSize <= 0)
            throw new InvalidOperationException("filelist.xml 里没有 update.zip 的大小或哈希, 没法校验下载结果。删除这个包的下载目录后重新下载");

        var zip = Path.Combine(folder, "update.zip");
        progress?.Report(new DriverProgress("下载", File.Exists(zip) ? expectedSize : 0, expectedSize));
        await DownloadFileAsync(new Uri(update.Offer.BaseUri, "update.zip"), update.Offer.ReserveHost, zip, expectedSize, Child(entry, "sha256"), progress, token).ConfigureAwait(false);
        progress?.Report(new DriverProgress("校验", expectedSize, expectedSize));

        return new DriverPackage(update, ExtractVerified(zip, folder), NeedReboot(changelog), expectedSize);
    }

    private static bool NeedReboot(string changelog)
    {
        try
        {
            return XDocument.Parse(changelog).Descendants("needReboot").Any(item => item.Value.Trim() == "1");
        }
        catch (XmlException)
        {
            // 只用来提示, 读不出来不影响安装
            return false;
        }
    }

    private static string Child(XElement item, string name) => item.Element(name)?.Value.Trim() ?? string.Empty;

    /// <summary>解开 update.zip, 校验里面每个程序的签名; 有一个不对就删掉整个包。</summary>
    private static string ExtractVerified(string zip, string folder)
    {
        var target = Path.Combine(folder, "extracted");
        if (Directory.Exists(target))
            Directory.Delete(target, true);
        Directory.CreateDirectory(target);
        long total = 0;
        var limit = UnpackedLimit(new FileInfo(zip).Length);
        using (var archive = ZipFile.OpenRead(zip))
        {
            // 只按文件名落地: 包里是一个安装程序, 不保留它自带的目录结构
            foreach (var member in archive.Entries)
            {
                if (member.Name.Length == 0)
                    continue;
                if ((total += member.Length) > limit)
                    throw new InvalidOperationException("update.zip 解开后的内容超出预期的大小, 不要安装。删除这个包的下载目录后重新下载");
                member.ExtractToFile(Path.Combine(target, member.Name));
            }
        }

        var installers = new List<FileInfo>();
        foreach (var file in Directory.EnumerateFiles(target, "*.exe"))
        {
            var signature = Authenticode.Verify(file);
            if (signature.SignedBy(Authenticode.Honor))
                installers.Add(new FileInfo(file));
            else
            {
                Directory.Delete(folder, true);
                throw new InvalidOperationException($"{Path.GetFileName(file)} 的签名校验没有通过 ({signature.Error ?? $"签名者是 {signature.CommonName}"})。重新下载; 仍然如此说明这个包有问题, 不要安装");
            }
        }
        var installer = installers.OrderByDescending(file => file.Length).FirstOrDefault()
            ?? throw new InvalidOperationException("update.zip 里没有安装程序。删除这个包的下载目录后重新下载");
        return installer.FullName;
    }

    private static async Task<string> DownloadTextAsync(Uri uri, string reserveHost, CancellationToken token) =>
        Encoding.UTF8.GetString(await WithSpareAsync(uri, reserveHost, address => GetBytesAsync(address, token), token).ConfigureAwait(false));

    private static async Task<byte[]> GetBytesAsync(Uri address, CancellationToken token)
    {
        using var response = await DriverUpdateCheck.Client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException("CDN 上没有这个文件, 这个版本可能已经下架; 重新检查驱动更新");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"CDN 回了 HTTP {(int)response.StatusCode}");
        var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        if (bytes.LongLength > MaxDescriptionBytes)
            throw new InvalidOperationException($"{Path.GetFileName(address.AbsolutePath)} 超出预期的大小");
        return bytes;
    }

    private static async Task DownloadFileAsync(Uri uri, string reserveHost, string target, long expectedSize, string expectedHash, IProgress<DriverProgress>? progress, CancellationToken token)
    {
        var part = target + ".part";
        if (!Matches(target, expectedSize) || !string.Equals(await HashAsync(target, token).ConfigureAwait(false), expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            await WithSpareAsync(uri, reserveHost, address => DownloadIntoAsync(address, part, expectedSize, progress, token), token).ConfigureAwait(false);
            if (!Matches(part, expectedSize) || !string.Equals(await HashAsync(part, token).ConfigureAwait(false), expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                throw new InvalidOperationException("update.zip 下载后与清单对不上 (大小或 SHA-256)。重新下载会从头再来; 仍然如此说明 CDN 上的包与清单不一致, 不要安装");
            }
            File.Move(part, target, true);
        }
        progress?.Report(new DriverProgress("下载", expectedSize, expectedSize));

        static bool Matches(string path, long size) => File.Exists(path) && new FileInfo(path).Length == size;
    }

    private static async Task<long> DownloadIntoAsync(Uri address, string part, long expectedSize, IProgress<DriverProgress>? progress, CancellationToken token)
    {
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have >= expectedSize)
        {
            // 上次下完的那份没有通过校验
            File.Delete(part);
            have = 0;
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (have > 0)
            request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await DriverUpdateCheck.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have > 0)
        {
            // 服务器没有保留这个断点的位置: 从头下载
            response.Dispose();
            request.Dispose();
            File.Delete(part);
            return await DownloadIntoAsync(address, part, expectedSize, progress, token).ConfigureAwait(false);
        }
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"CDN 回了 HTTP {(int)response.StatusCode}");
        var append = have > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        await using var file = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, useAsync: true);
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = new byte[1 << 16];
        long done = file.Length;
        var reported = DateTime.UtcNow;
        while (true)
        {
            stall.CancelAfter(StallTimeout);
            int read;
            try
            {
                read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"下载连续 {(int)StallTimeout.TotalSeconds} 秒没有收到数据", e);
            }
            if (read == 0)
                return done;
            done += read;
            await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            if (DateTime.UtcNow - reported > TimeSpan.FromMilliseconds(200))
            {
                reported = DateTime.UtcNow;
                progress?.Report(new DriverProgress("下载", Math.Min(done, expectedSize), expectedSize));
            }
        }
    }

    /// <summary>先试服务器给的主地址, 不行再试备用主机。都不行时带原因抛出。</summary>
    private static async Task<T> WithSpareAsync<T>(Uri primary, string reserveHost, Func<Uri, Task<T>> attempt, CancellationToken token)
    {
        try
        {
            return await attempt(primary).ConfigureAwait(false);
        }
        catch (Exception first) when (first is not OperationCanceledException || !token.IsCancellationRequested)
        {
            var failure = first;
            // 备用主机与主主机相同时没有得换
            if (Addresses(primary, reserveHost).Skip(1).FirstOrDefault() is { } spare)
            {
                try
                {
                    return await attempt(spare).ConfigureAwait(false);
                }
                catch (Exception second) when (second is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    failure = second;
                }
            }
            throw new InvalidOperationException($"下载 {primary.AbsolutePath} 失败 ({failure.Message})。确认网络可用后重试, 已下载的部分会保留", failure);
        }
    }

    /// <summary>备用主机: 服务器给的是一个主机名或完整地址, 与主地址相同时没有备用。</summary>
    private static List<Uri> Addresses(Uri primary, string reserveHost)
    {
        var result = new List<Uri> { primary };
        if (Uri.TryCreate(reserveHost, UriKind.Absolute, out var absolute) && absolute.Host != primary.Host)
            result.Add(new Uri(new UriBuilder(absolute) { Scheme = "https", Port = 443 }.Uri, primary.AbsolutePath));
        else if (reserveHost.Length > 0 && !string.Equals(reserveHost, primary.Host, StringComparison.OrdinalIgnoreCase))
            result.Add(new UriBuilder(primary) { Host = reserveHost }.Uri);
        return result;
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = File.OpenRead(path);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
