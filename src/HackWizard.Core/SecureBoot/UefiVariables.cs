#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HackWizard.Core.SecureBoot;

public sealed record EslEntry(Guid Type, Guid Owner, byte[] Data)
{
    public bool IsX509 => Type == Esl.CertX509;
    public string Describe()
    {
        if (IsX509) { try { return "X509: " + new X509Certificate2(Data).Subject; } catch { return "X509: (unreadable)"; } }
        if (Type == Esl.CertSha256) return "SHA256: " + Convert.ToHexString(Data);
        return "Other: " + Type;
    }
}

/// <summary>EFI_SIGNATURE_LIST encoding / parsing.</summary>
public static class Esl
{
    public static readonly Guid CertX509 = new("a5c059a1-94e4-4aa7-87b5-ab155c2bf072");
    public static readonly Guid CertSha256 = new("c1c41626-504c-4092-aca9-41f936934328");

    public static byte[] X509(byte[] certDer, Guid owner)
    {
        int sigSize = 16 + certDer.Length;
        using var ms = new MemoryStream();
        ms.Write(CertX509.ToByteArray());
        ms.Write(BitConverter.GetBytes((uint)(28 + sigSize)));
        ms.Write(BitConverter.GetBytes(0u));
        ms.Write(BitConverter.GetBytes((uint)sigSize));
        ms.Write(owner.ToByteArray());
        ms.Write(certDer);
        return ms.ToArray();
    }

    public static byte[] Sha256(IReadOnlyCollection<byte[]> hashes, Guid owner)
    {
        using var ms = new MemoryStream();
        ms.Write(CertSha256.ToByteArray());
        ms.Write(BitConverter.GetBytes((uint)(28 + 48 * hashes.Count)));
        ms.Write(BitConverter.GetBytes(0u));
        ms.Write(BitConverter.GetBytes(48u));
        foreach (var h in hashes)
        {
            if (h.Length != 32) throw new ArgumentException("SHA-256 hash must be 32 bytes.");
            ms.Write(owner.ToByteArray());
            ms.Write(h);
        }
        return ms.ToArray();
    }

    public static List<EslEntry> Parse(byte[]? blob)
    {
        var list = new List<EslEntry>();
        if (blob == null) return list;
        int p = 0;
        while (p + 28 <= blob.Length)
        {
            var type = new Guid(blob.AsSpan(p, 16));
            int listSize = BitConverter.ToInt32(blob, p + 16);
            int headerSize = BitConverter.ToInt32(blob, p + 20);
            int sigSize = BitConverter.ToInt32(blob, p + 24);
            if (listSize < 28 || p + listSize > blob.Length || sigSize < 16) break;
            for (int e = p + 28 + headerSize; e + sigSize <= p + listSize; e += sigSize)
                list.Add(new EslEntry(type, new Guid(blob.AsSpan(e, 16)), blob.AsSpan(e + 16, sigSize - 16).ToArray()));
            p += listSize;
        }
        return list;
    }

    public static bool ContainsCert(byte[]? blob, byte[] certDer) =>
        Parse(blob).Any(e => e.IsX509 && e.Data.AsSpan().SequenceEqual(certDer));
}

/// <summary>Builds EFI_VARIABLE_AUTHENTICATION_2 payloads (time-based authenticated writes).</summary>
public static class AuthenticatedVariable
{
    public const uint NonVolatile = 0x1, BootService = 0x2, Runtime = 0x4, TimeBasedAuth = 0x20, AppendWrite = 0x40;
    public const uint SecureBootAttrs = NonVolatile | BootService | Runtime | TimeBasedAuth;
    private static readonly Guid CertTypePkcs7 = new("4aafd29d-68df-49ee-8aa9-347d375665a7");

    public static byte[] EfiTime(DateTime utc)
    {
        var t = new byte[16];
        BitConverter.GetBytes((ushort)utc.Year).CopyTo(t, 0);
        t[2] = (byte)utc.Month; t[3] = (byte)utc.Day; t[4] = (byte)utc.Hour; t[5] = (byte)utc.Minute; t[6] = (byte)utc.Second;
        return t;
    }

    public static byte[] Build(string name, Guid vendor, uint attributes, DateTime utc, byte[] data, X509Certificate2 signer)
    {
        byte[] time = EfiTime(utc);
        byte[] signable;
        using (var ms = new MemoryStream())
        {
            ms.Write(Encoding.Unicode.GetBytes(name));
            ms.Write(vendor.ToByteArray());
            ms.Write(BitConverter.GetBytes(attributes));
            ms.Write(time);
            ms.Write(data);
            signable = ms.ToArray();
        }
        byte[] p7 = BuildDetachedSignedData(signable, signer);
        using var o = new MemoryStream();
        o.Write(time);
        o.Write(BitConverter.GetBytes((uint)(24 + p7.Length)));
        o.Write(BitConverter.GetBytes((ushort)0x0200));
        o.Write(BitConverter.GetBytes((ushort)0x0EF1));
        o.Write(CertTypePkcs7.ToByteArray());
        o.Write(p7);
        o.Write(data);
        return o.ToArray();
    }

    internal static byte[] BuildDetachedSignedData(byte[] content, X509Certificate2 signer)
    {
        using var rsa = signer.GetRSAPrivateKey() ?? throw new InvalidOperationException("Certificate has no private key.");
        byte[] sig = rsa.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        byte[] sha256Alg = Der.Seq(Der.Oid(Oids.Sha256), Der.Null());
        byte[] signerInfo = Der.Seq(Der.SmallInt(1), Der.IssuerAndSerial(signer.RawData), sha256Alg,
            Der.Seq(Der.Oid(Oids.RsaEncryption), Der.Null()), Der.OctetString(sig));
        return Der.Seq(Der.SmallInt(1), Der.Set(sha256Alg), Der.Seq(Der.Oid(Oids.Data)), Der.Ctx(0, signer.RawData), Der.Set(signerInfo));
    }
}

/// <summary>Read/write UEFI variables through the Windows firmware API (same API Set-SecureBootUEFI uses).</summary>
public static class UefiFirmware
{
    public static readonly Guid GlobalVariable = new("8be4df61-93ca-11d2-aa0d-00e098032b8c");
    public static readonly Guid ImageSecurityDatabase = new("d719b2cb-3d3a-4596-a3bc-dad00e67656f");
    public static Guid VendorFor(string name) => name is "db" or "dbx" ? ImageSecurityDatabase : GlobalVariable;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFirmwareEnvironmentVariableExW(string lpName, string lpGuid, byte[] pBuffer, uint nSize, out uint pdwAttribubutes);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetFirmwareEnvironmentVariableExW(string lpName, string lpGuid, byte[] pValue, uint nSize, uint dwAttributes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFirmwareType(out uint firmwareType);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges newState, int len, IntPtr prev, IntPtr retLen);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges { public uint Count; public long Luid; public uint Attributes; }

    private static bool _privilegeEnabled;

    private static void EnablePrivilege()
    {
        if (_privilegeEnabled) return;
        if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out var token)) throw new Win32Exception();
        try
        {
            if (!LookupPrivilegeValueW(null, "SeSystemEnvironmentPrivilege", out long luid)) throw new Win32Exception();
            var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 0x2 };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0)
                throw new InvalidOperationException("HackWizard must run as Administrator to read/write Secure Boot keys.");
        }
        finally { CloseHandle(token); }
        _privilegeEnabled = true;
    }

    public static bool IsUefi => GetFirmwareType(out uint t) && t == 2;

    public static byte[]? Read(string name, Guid? vendor = null)
    {
        EnablePrivilege();
        string g = "{" + (vendor ?? VendorFor(name)) + "}";
        for (uint size = 64 * 1024; size <= 4 * 1024 * 1024; size *= 4)
        {
            var buf = new byte[size];
            uint n = GetFirmwareEnvironmentVariableExW(name, g, buf, size, out _);
            if (n > 0) return buf.AsSpan(0, (int)n).ToArray();
            int err = Marshal.GetLastWin32Error();
            if (err == 203) return null;
            if (err != 122) throw new Win32Exception(err, $"Reading UEFI variable '{name}' failed.");
        }
        throw new InvalidOperationException($"UEFI variable '{name}' is too large.");
    }

    public static byte? ReadByte(string name)
    {
        var d = Read(name, GlobalVariable);
        return d is { Length: > 0 } ? d[0] : null;
    }

    public static void Write(string name, byte[] payload, uint attributes)
    {
        EnablePrivilege();
        string g = "{" + VendorFor(name) + "}";
        if (!SetFirmwareEnvironmentVariableExW(name, g, payload, (uint)payload.Length, attributes))
        {
            int err = Marshal.GetLastWin32Error();
            string hint = err switch
            {
                5 => "Access denied: make sure the laptop is in Setup Mode and HackWizard is running as Administrator.",
                19 => "The firmware rejected the write (write-protected). Re-enter Setup Mode in the BIOS and try again.",
                1 => "The firmware does not allow this write from Windows.",
                _ => "The firmware rejected the key or its signature."
            };
            throw new Win32Exception(err, $"Writing '{name}' failed (Win32 error {err}). {hint}");
        }
    }
}
