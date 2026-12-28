using System.Runtime.InteropServices;
using System.Text;

namespace DeskMate.Interop;

/// <summary>
/// 使用 Windows DPAPI（当前用户作用域）保护本地敏感字段（如 AI API Key）。
/// 落盘格式带 <c>dpapi:</c> 前缀；未带前缀的旧明文值可无缝读取并在下次保存时自动加密。
/// </summary>
public static class SecretProtector
{
    public const string Prefix = "dpapi:";
    private const int CryptProtectUiForbidden = 0x1;

    /// <summary>将明文加密为带前缀的 Base64 字符串；空串原样返回。</summary>
    public static string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        if (plaintext.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return plaintext;
        }

        var raw = Encoding.UTF8.GetBytes(plaintext);
        if (!TryProtectBytes(raw, out var encrypted))
        {
            return plaintext;
        }

        return Prefix + Convert.ToBase64String(encrypted);
    }

    /// <summary>解密带前缀的密文；不带前缀则按旧版明文原样返回；解密失败返回空串。</summary>
    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return string.Empty;
        }

        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return stored;
        }

        try
        {
            var cipher = Convert.FromBase64String(stored[Prefix.Length..]);
            return TryUnprotectBytes(cipher, out var plain)
                ? Encoding.UTF8.GetString(plain)
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool TryProtectBytes(byte[] plainBytes, out byte[] encryptedBytes)
    {
        encryptedBytes = Array.Empty<byte>();
        var input = new DataBlob();
        var output = new DataBlob();

        try
        {
            input.cbData = plainBytes.Length;
            input.pbData = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, input.pbData, plainBytes.Length);

            if (!CryptProtectData(ref input, "DeskMate", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
            {
                return false;
            }

            encryptedBytes = new byte[output.cbData];
            Marshal.Copy(output.pbData, encryptedBytes, 0, output.cbData);
            return true;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(input.pbData);
            }

            if (output.pbData != IntPtr.Zero)
            {
                LocalFree(output.pbData);
            }
        }
    }

    private static bool TryUnprotectBytes(byte[] encryptedBytes, out byte[] plainBytes)
    {
        plainBytes = Array.Empty<byte>();
        var input = new DataBlob();
        var output = new DataBlob();

        try
        {
            input.cbData = encryptedBytes.Length;
            input.pbData = Marshal.AllocHGlobal(encryptedBytes.Length);
            Marshal.Copy(encryptedBytes, 0, input.pbData, encryptedBytes.Length);

            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
            {
                return false;
            }

            plainBytes = new byte[output.cbData];
            Marshal.Copy(output.pbData, plainBytes, 0, output.cbData);
            return true;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(input.pbData);
            }

            if (output.pbData != IntPtr.Zero)
            {
                LocalFree(output.pbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
