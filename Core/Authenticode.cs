using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HHelper.Core;

/// <summary>一个文件的签名校验结果。Organization 是签名者证书里的组织名, CommonName 是公用名。</summary>
public sealed record SignatureInfo(bool Valid, string Organization, string CommonName, string? Error)
{
    /// <summary>签名有效, 且签名者的组织名或公用名就是这一家。</summary>
    public bool SignedBy(string organization) =>
        Valid && (Matches(Organization, organization) || Matches(CommonName, organization));

    private static bool Matches(string value, string expected) => string.Equals(value.Trim(), expected, StringComparison.OrdinalIgnoreCase);
}

public static class Authenticode
{
    /// <summary>荣耀设备的代码签名证书。</summary>
    public const string Honor = "Honor Device Co., Ltd.";

    private const uint UiNone = 2, ChoiceFile = 1, StateVerify = 1, StateClose = 2;

    /// <summary>只用本机缓存的证书与吊销列表, 不联网取, 不弹界面; 离线时也能验完。</summary>
    private const uint CacheOnlyUrlRetrieval = 0x1000;

    /// <summary>系统的文件签名验证 (WINTRUST_ACTION_GENERIC_VERIFY_V2): 内容与签名是否相符、证书链是否受信任。</summary>
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    /// <summary>
    /// 验证文件的签名并取签名者, 做法与荣耀电脑管家相同: 系统验签通过后再看签名者是不是预期的那一家。
    /// 文件没有签名、内容被改动过、证书链不受信任时 Valid 为 false, 原因在 Error 里。
    /// </summary>
    public static SignatureInfo Verify(string path)
    {
        var file = new TrustFileInfo { Size = (uint)Marshal.SizeOf<TrustFileInfo>(), FilePath = path };
        var data = new TrustData
        {
            Size = (uint)Marshal.SizeOf<TrustData>(),
            UiChoice = UiNone,
            UnionChoice = ChoiceFile,
            File = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFileInfo>()),
            StateAction = StateVerify,
            ProviderFlags = CacheOnlyUrlRetrieval,
        };
        int status;
        try
        {
            Marshal.StructureToPtr(file, data.File, false);
            status = WinVerifyTrust(new IntPtr(-1), in GenericVerifyV2, ref data);
        }
        finally
        {
            data.StateAction = StateClose;
            WinVerifyTrust(new IntPtr(-1), in GenericVerifyV2, ref data);
            // 写入结构时给文件路径单独分配了内存, 要先释放结构里的字段, 再释放结构本身
            Marshal.DestroyStructure<TrustFileInfo>(data.File);
            Marshal.FreeHGlobal(data.File);
        }
        if (status != 0)
            return new SignatureInfo(false, string.Empty, string.Empty, ErrorText(status));
        // 这个接口只是从签名里取出签名者证书; .NET 没有别的办法做到这一点
#pragma warning disable SYSLIB0057
        using var certificate = X509Certificate2.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
        return new SignatureInfo(true, Attribute(certificate.Handle, "2.5.4.10"), Attribute(certificate.Handle, "2.5.4.3"), null);
    }

    private static string ErrorText(int status) => status switch
    {
        unchecked((int)0x800B0100) => "文件没有签名",
        // 系统在文件里找不到可以做签名验证的内容 (不是可执行文件, 或里面没有签名块)
        unchecked((int)0x800B0003) or unchecked((int)0x800B0006) => "文件里没有可验证的签名",
        unchecked((int)0x800B0109) => "签名证书的根不受这台电脑信任",
        unchecked((int)0x800B0101) => "签名证书已过期, 或这台电脑的时间不对",
        unchecked((int)0x800B010C) => "签名证书已被吊销",
        unchecked((int)0x80096010) => "文件内容与签名不符, 可能被改动过或没有下载完整",
        _ => $"系统验签返回 0x{status:X8}",
    };

    /// <summary>证书主体里某个属性的值, 如 2.5.4.10 是组织名, 2.5.4.3 是公用名。</summary>
    private static string Attribute(IntPtr certificate, string objectId)
    {
        var length = CertGetNameString(certificate, NameAttrType, 0, objectId, null, 0);
        if (length <= 1)
            return string.Empty;
        var buffer = new StringBuilder((int)length);
        CertGetNameString(certificate, NameAttrType, 0, objectId, buffer, (uint)length);
        return buffer.ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, in Guid action, ref TrustData data);

    // CERT_NAME_ATTR_TYPE: 取主体里指定对象标识符的值
    private const uint NameAttrType = 3;

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, EntryPoint = "CertGetNameStringW")]
    private static extern uint CertGetNameString(IntPtr certificate, uint type, uint flags, [MarshalAs(UnmanagedType.LPStr)] string objectId, StringBuilder? name, uint size);
}
