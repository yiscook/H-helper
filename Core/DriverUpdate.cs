using System.IO;
using System.Management;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;

namespace HHelper.Core;

/// <summary>检查请求里要用的机型信息。</summary>
public sealed record MachineInfo(string Product, string Sku, string? SerialNumber, string? DiskModel, string? DiskFirmware)
{
    /// <summary>设备标识: 序列号的 SHA-256, 小写十六进制。读不到序列号时为空串。</summary>
    public string Udid => SerialNumber is { Length: > 0 } serial ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serial))) : string.Empty;

    public static MachineInfo Read()
    {
        using var firmware = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        var disk = InternalDisk();
        return new MachineInfo(
            firmware?.GetValue("SystemProductName") as string ?? string.Empty,
            firmware?.GetValue("SystemSKU") as string ?? string.Empty,
            Query("SELECT SerialNumber FROM Win32_BIOS", item => item["SerialNumber"] as string),
            disk.Model,
            disk.Firmware);
    }

    /// <summary>
    /// 给读不到比较依据的固件补上显示用的版本。固态硬盘的固件版本与管家驱动页显示的是同一个值,
    /// 但管家在请求里报的是另一个版本号, 所以这里只用来显示, 不参与比较。
    /// </summary>
    public IReadOnlyList<DriverState> WithDisplayVersions(IReadOnlyList<DriverState> states) =>
        DiskFirmware is { Length: > 0 } firmware
            ? states.Select(state => state.Entry.Package == "SSD" && state.Version.Length == 0
                ? state with { DisplayVersion = firmware, DisplayVersionNote = "硬盘报的固件修订号" } : state).ToList()
            : states;

    /// <summary>内置硬盘的型号与固件版本; 外接盘排在后面, 不取。</summary>
    private static (string? Model, string? Firmware) InternalDisk()
    {
        using var searcher = new ManagementObjectSearcher("SELECT Model, FirmwareRevision, InterfaceType FROM Win32_DiskDrive");
        using var results = searcher.Get();
        foreach (ManagementObject item in results)
        {
            using (item)
            {
                if (item["InterfaceType"] as string != "USB" && item["Model"] as string is { } model)
                    return (model.Trim(), (item["FirmwareRevision"] as string)?.Trim());
            }
        }
        return (null, null);
    }

    private static string? Query(string select, Func<ManagementObject, string?> pick)
    {
        using var searcher = new ManagementObjectSearcher(select);
        using var results = searcher.Get();
        foreach (ManagementObject item in results)
        {
            using (item)
            {
                if (pick(item) is { } text && text.Trim().Length > 0)
                    return text.Trim();
            }
        }
        return null;
    }
}

/// <summary>服务器为某一项给出的版本。BaseUri 是描述文件与包所在的目录, 以 full/ 结尾。</summary>
public sealed record DriverOffer(int Id, string Version, string VersionId, Uri BaseUri, string ReserveHost);

/// <summary>一项可以装的新版本。</summary>
public sealed record DriverUpdate(DriverState State, DriverOffer Offer);

/// <summary>一次检查的结果。Updates 是可以装的新版本, Unreadable 是服务器有包、但本机读不到当前版本而没法比较的项。</summary>
public sealed record DriverCheckResult(IReadOnlyList<DriverUpdate> Updates, IReadOnlyList<DriverState> Unreadable, IReadOnlyList<DriverOffer> Offered);

public static class DriverUpdateCheck
{
    /// <summary>管家的驱动管理用的检查接口。</summary>
    private static readonly Uri Endpoint = new("https://update.platform.hihonorcloud.com/hid_and_common/v2/CheckEx.action?latest=true&verType=true&defenceHijack=true");

    /// <summary>检查与下载共用的连接。没有整体超时, 超时由各个请求自己控制。</summary>
    internal static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly string Version = typeof(DriverUpdateCheck).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    // 请求只发给更新服务器, 不进网页, 硬件 ID 里的 & 保持原样
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// 向更新服务器查一遍新版本。本机各项的状态合在一个请求里发, 服务器回“有包的全部版本”, 新旧由这里比较得出。
    /// 结果里的 Unreadable 是服务器有包、但本机读不到当前版本而没法比较的项。
    /// </summary>
    public static async Task<DriverCheckResult> RunAsync(IReadOnlyList<DriverState> states, MachineInfo machine, CancellationToken token = default)
    {
        if (!string.Equals(machine.Product, DriverCatalog.ProductName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"这台机器的机型是 {(machine.Product.Length > 0 ? machine.Product : "读不到")}, 驱动清单只有 {DriverCatalog.ProductName} 的, 没法检查驱动更新");
        if (machine.SerialNumber is not { Length: > 0 })
            throw new InvalidOperationException("读不到设备序列号, 更新服务器缺了它只列出少数几项驱动; 重新运行一次, 仍然读不到就不要用这项功能");

        string text;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = new StringContent(BuildRequest(states, machine), Encoding.UTF8, "application/json") };
            request.Headers.Add("x-requestId", "20250430-bccd-990a-d2b9-bccd990ad2bd");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            // 应答头把字符集写成 utf8, .NET 不认这个名字, 所以自己按 UTF-8 解码
            text = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"更新服务器回了 HTTP {(int)response.StatusCode}。确认能连上 {Endpoint.Host}, 稍后重新检查");
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException($"连接 {Endpoint.Host} 超时。确认网络可用后重新检查", e);
        }
        catch (HttpRequestException e)
        {
            throw new InvalidOperationException($"连不上 {Endpoint.Host} ({e.Message})。确认网络可用、系统时间正确后重新检查", e);
        }
        return Parse(text, states, machine);
    }

    /// <summary>请求体。键的顺序与管家发出的一致。</summary>
    internal static string BuildRequest(IReadOnlyList<DriverState> states, MachineInfo machine)
    {
        var dashboard = new StringBuilder($"H-Helper:{Version};");
        foreach (var state in states)
            dashboard.Append(state.Entry.Package).Append(':').Append(state.RequestVersion).Append(';');
        var components = states.Select(state => new Component(state.Entry.Package, state.Entry.Package, PackageType(state.Entry, machine), state.RequestVersion, state.RequestVersion, state.Entry.Id.ToString())).ToArray();
        var rules = new Rules(machine.Sku, dashboard.ToString(), Version, DriverCatalog.Model, string.Empty,
            System.Globalization.CultureInfo.CurrentUICulture.Name, OperatingSystem(), machine.SerialNumber!, machine.Udid);
        return JsonSerializer.Serialize(new Request(components, rules), Json);
    }

    private static DriverCheckResult Parse(string text, IReadOnlyList<DriverState> states, MachineInfo machine)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(text);
            root = document.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("更新服务器的应答不是预期的格式。稍后重新检查; 一直如此说明接口变了", e);
        }
        var status = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("status", out var value) ? value.ToString() : null;
        if (status == "1")
            return new DriverCheckResult(Array.Empty<DriverUpdate>(), Array.Empty<DriverState>(), Array.Empty<DriverOffer>());
        if (status != "0")
            throw new InvalidOperationException($"更新服务器没有给出结果 (status {status ?? "缺失"})。确认机型与序列号读取正常后重新检查");
        if (machine.Sku.Length == 0)
            throw new InvalidOperationException("读不到机型配置 (SKU), 更新服务器缺了它会漏掉几项驱动; 重新运行一次, 仍然读不到就不要用这项功能");

        var offered = new SortedDictionary<int, JsonElement>();
        if (root.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Array)
            foreach (var component in components.EnumerateArray())
                if (component.TryGetProperty("componentID", out var id) && id.TryGetInt32(out var number))
                    offered[number] = component;

        var offers = offered.Select(pair => new DriverOffer(pair.Key, Text(pair.Value, "version"), Text(pair.Value, "versionID"), Location(pair.Value), Text(pair.Value, "reserveUrl")))
            .ToDictionary(offer => offer.Id);
        var updates = new List<DriverUpdate>();
        var unreadable = new List<DriverState>();
        foreach (var state in states)
        {
            if (!offers.TryGetValue(state.Entry.Id, out var offer))
                continue;
            if (!state.Comparable)
            {
                unreadable.Add(state);
                continue;
            }
            if (state.Version.Length > 0 && DriverStateReader.CompareVersions(offer.Version, state.Version) <= 0)
                continue;
            updates.Add(new DriverUpdate(state, offer));
        }
        return new DriverCheckResult(updates, unreadable, offers.Values.ToList());
    }

    /// <summary>服务器给的是明文地址, 实际下载走 HTTPS; 包与描述文件在它下面的 full/ 里。</summary>
    private static Uri Location(JsonElement component) => new(new UriBuilder(Text(component, "url")) { Scheme = "https", Port = 443 }.Uri, "full/");

    private static string PackageType(DriverEntry entry, MachineInfo machine) => entry.Package switch
    {
        "BIOS" => machine.Product,
        "SSD" => machine.DiskModel ?? string.Empty,
        _ => entry.PackageType,
    };

    private static string OperatingSystem() =>
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName", null) as string
        ?? Environment.OSVersion.ToString();

    private static string Text(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private sealed record Component(string AppName, string PackageName, string PackageType, string PackageVersionCode, string PackageVersionName, string componentID);

    private sealed record Rules(string C_version, string Dashboard, string DashboardFlash, string DeviceName, string FirmWare, string Language, string OS, string deviceId, string udid);

    private sealed record Request(Component[] components, Rules rules);
}
