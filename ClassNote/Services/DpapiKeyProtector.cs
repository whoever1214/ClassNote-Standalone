using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ClassNote.Services;

/// <summary>
/// 基于 Windows DPAPI（CryptProtectData / CryptUnprotectData，CurrentUser 作用域）
/// 的敏感字符串加解密，用于本地 API Key 落盘保护。
///
/// 说明：加密结果绑定当前 Windows 用户；换用户/换机器后无法解密（这是 DPAPI 的设计语义，
/// 也意味着迁移机器需重新配置 Key）。解密失败时返回空串，由上层提示用户重新配置。
///
/// v1.2 加固：加密时附加**应用专属熵**（<see cref="Entropy"/>）。
/// 旧实现不带熵，于是同一 Windows 用户下的**任何进程**（别的软件、脚本、恶意程序）
/// 都能直接 `CryptUnprotectData` 出用户填的 API Key —— 等于"存了密文但钥匙插在锁上"。
/// 带上只有本应用知道的熵之后，明文只对本应用可见。
///
/// 兼容：老版本的密文前缀是 <c>dpapi:</c>（无熵），新版写入 <c>dpapi2:</c>（有熵）。
/// 读取时两种都认、更早的明文也认；<see cref="IsLegacyCipher"/> / <see cref="IsProtected"/>
/// 让上层在启动时把旧格式**原地重写**为新格式，用户不需要重新填 Key。
/// </summary>
internal static class DpapiKeyProtector
{
    /// <summary>v1.1 及更早写入的密文前缀（无附加熵）。</summary>
    private const string LegacyPrefix = "dpapi:";

    /// <summary>v1.2 起写入的密文前缀（带应用熵）。</summary>
    private const string Prefix = "dpapi2:";

    /// <summary>
    /// 应用专属附加熵：只有本应用知道这串字节，别的进程即便以同一用户身份运行，
    /// 也解不开 <c>dpapi2:</c> 密文。
    /// ⚠️ 一旦发布就**不能再改**，否则已存盘的密钥全部失效（用户得重新填一次）。
    /// </summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ClassNote.LocalApiKey.v2");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn, string? szDataDescr, ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn, string? szDataDescr, ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>加密明文 Key，返回带前缀的 Base64（空输入返回空串）。</summary>
    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        // 已经加密过就不再套一层（否则密文的密文永远解不回来）
        if (plainText.StartsWith(Prefix, StringComparison.Ordinal) ||
            plainText.StartsWith(LegacyPrefix, StringComparison.Ordinal))
            return plainText;

        var inBlob = CreateBlob(Encoding.UTF8.GetBytes(plainText));
        var entropy = CreateBlob(Entropy);
        var outBlob = new DATA_BLOB();
        try
        {
            if (!CryptProtectData(ref inBlob, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 0, ref outBlob))
                throw new InvalidOperationException("CryptProtectData 失败，错误码 " + Marshal.GetLastWin32Error());
            var cipher = ReadBlob(outBlob);
            return Prefix + Convert.ToBase64String(cipher);
        }
        finally
        {
            FreeBlob(inBlob);
            FreeBlob(entropy);
            FreeBlob(outBlob);
        }
    }

    /// <summary>
    /// 按 **v1.1 及更早的格式**（<c>dpapi:</c> 前缀、不带附加熵）产出一个密文。
    ///
    /// 只给测试用：升级路径最关键的一步是"能把老密文解出来、并重写成新格式"，
    /// 而 <see cref="Protect"/> 现在只会产出新格式，测试没有别的办法造出真·老密文。
    /// 没有它，`dpapi:` 分支的解密正确性只能靠肉眼审代码——那正是"测试全绿但所有存量用户
    /// 升级后 Key 全部失效"这类事故的温床。
    /// </summary>
    internal static string ProtectLegacyForTests(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";

        var inBlob = CreateBlob(Encoding.UTF8.GetBytes(plainText));
        var entropy = new DATA_BLOB();   // 旧格式：不用熵
        var outBlob = new DATA_BLOB();
        try
        {
            if (!CryptProtectData(ref inBlob, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 0, ref outBlob))
                throw new InvalidOperationException("CryptProtectData 失败，错误码 " + Marshal.GetLastWin32Error());
            return LegacyPrefix + Convert.ToBase64String(ReadBlob(outBlob));
        }
        finally
        {
            FreeBlob(inBlob);
            FreeBlob(outBlob);
        }
    }

    /// <summary>
    /// 解密存储值。带前缀则按对应格式解密；无前缀视为旧版明文原样返回；解密失败返回空串。
    /// </summary>
    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";

        if (stored.StartsWith(Prefix, StringComparison.Ordinal))
            return TryUnprotect(stored.Substring(Prefix.Length), useEntropy: true);

        if (stored.StartsWith(LegacyPrefix, StringComparison.Ordinal))
            return TryUnprotect(stored.Substring(LegacyPrefix.Length), useEntropy: false);

        return stored; // 更早的版本曾明文落盘，兼容读取（下次保存会被重新加密）
    }

    /// <summary>
    /// 是否为"旧格式（无熵）密文"——上层据此在启动时把密文重写为带熵的新格式。
    /// </summary>
    public static bool IsLegacyCipher(string? stored)
        => !string.IsNullOrEmpty(stored)
           && !stored.StartsWith(Prefix, StringComparison.Ordinal)
           && stored.StartsWith(LegacyPrefix, StringComparison.Ordinal);

    /// <summary>
    /// 是否为本应用加密后的密文（任一版本）。用于判断"这串值能不能算已配置"。
    /// </summary>
    public static bool IsProtected(string? stored)
        => !string.IsNullOrEmpty(stored)
           && (stored.StartsWith(Prefix, StringComparison.Ordinal)
               || stored.StartsWith(LegacyPrefix, StringComparison.Ordinal));

    private static string TryUnprotect(string base64, bool useEntropy)
    {
        try
        {
            var cipher = Convert.FromBase64String(base64);
            var inBlob = CreateBlob(cipher);
            var entropy = useEntropy ? CreateBlob(Entropy) : new DATA_BLOB();
            var outBlob = new DATA_BLOB();
            try
            {
                if (!CryptUnprotectData(ref inBlob, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 0, ref outBlob))
                    return ""; // 解密失败（换用户/机器，或熵不匹配）→ 视为无 Key
                return Encoding.UTF8.GetString(ReadBlob(outBlob));
            }
            finally
            {
                FreeBlob(inBlob);
                FreeBlob(entropy);
                FreeBlob(outBlob);
            }
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Key 的不可逆指纹（SHA-256 十六进制）。用于"设置是否改动过"的比较，
    /// 让界面缓存不必长期持有明文 Key。
    /// </summary>
    public static string Fingerprint(string? key)
        => string.IsNullOrEmpty(key)
            ? ""
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static DATA_BLOB CreateBlob(byte[] data)
    {
        var blob = new DATA_BLOB { cbData = data.Length };
        if (data.Length == 0)
            return blob;
        blob.pbData = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, blob.pbData, data.Length);
        return blob;
    }

    private static byte[] ReadBlob(DATA_BLOB blob)
    {
        if (blob.cbData <= 0 || blob.pbData == IntPtr.Zero) return Array.Empty<byte>();
        var data = new byte[blob.cbData];
        Marshal.Copy(blob.pbData, data, 0, blob.cbData);
        return data;
    }

    private static void FreeBlob(DATA_BLOB blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            LocalFree(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }
}
