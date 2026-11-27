#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HackWizard.Core.SecureBoot;

/// <summary>Layout of a PE/COFF (EFI) image: only the fields Authenticode needs.</summary>
public sealed class PeLayout
{
    public int ChecksumOffset { get; private set; }
    public int SecurityDirOffset { get; private set; } = -1;
    public int SizeOfHeaders { get; private set; }
    public uint CertTableOffset { get; private set; }
    public uint CertTableSize { get; private set; }
    public List<(int Ptr, int Size)> Sections { get; } = new();

    public static PeLayout Parse(byte[] f)
    {
        if (f.Length < 0x40 || f[0] != (byte)'M' || f[1] != (byte)'Z')
            throw new InvalidDataException("Not a PE/EFI image (missing MZ header).");
        int pe = BitConverter.ToInt32(f, 0x3C);
        if (pe <= 0 || pe + 24 > f.Length || f[pe] != (byte)'P' || f[pe + 1] != (byte)'E' || f[pe + 2] != 0 || f[pe + 3] != 0)
            throw new InvalidDataException("Not a PE/EFI image (missing PE signature).");
        int coff = pe + 4;
        int nSections = BitConverter.ToUInt16(f, coff + 2);
        int optSize = BitConverter.ToUInt16(f, coff + 16);
        int opt = coff + 20;
        ushort magic = BitConverter.ToUInt16(f, opt);
        bool plus = magic == 0x20B;
        if (!plus && magic != 0x10B) throw new InvalidDataException($"Unknown optional-header magic 0x{magic:X}.");
        var l = new PeLayout { ChecksumOffset = opt + 64, SizeOfHeaders = BitConverter.ToInt32(f, opt + 60) };
        int numRvaOff = opt + (plus ? 108 : 92);
        uint numRva = BitConverter.ToUInt32(f, numRvaOff);
        if (numRva > 4)
        {
            l.SecurityDirOffset = numRvaOff + 4 + 4 * 8;
            l.CertTableOffset = BitConverter.ToUInt32(f, l.SecurityDirOffset);
            l.CertTableSize = BitConverter.ToUInt32(f, l.SecurityDirOffset + 4);
        }
        int sec = opt + optSize;
        for (int i = 0; i < nSections; i++)
        {
            int e = sec + i * 40;
            if (e + 40 > f.Length) throw new InvalidDataException("Section table is truncated.");
            l.Sections.Add((BitConverter.ToInt32(f, e + 20), BitConverter.ToInt32(f, e + 16)));
        }
        if (l.SizeOfHeaders <= l.ChecksumOffset || l.SizeOfHeaders > f.Length) throw new InvalidDataException("Invalid SizeOfHeaders.");
        return l;
    }
}

/// <summary>
/// Native Authenticode signing of EFI binaries (equivalent of sbsign). The image hash follows the UEFI firmware
/// algorithm (EDK2 DxeImageVerificationLib): headers, sections sorted by file offset, then trailing data.
/// </summary>
public static class Authenticode
{
    public static byte[] FirmwareHash(byte[] f) => FirmwareHash(f, PeLayout.Parse(f));

    public static byte[] FirmwareHash(byte[] f, PeLayout l)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(f, 0, l.ChecksumOffset);
        int afterChecksum = l.ChecksumOffset + 4;
        if (l.SecurityDirOffset < 0) h.AppendData(f, afterChecksum, l.SizeOfHeaders - afterChecksum);
        else
        {
            h.AppendData(f, afterChecksum, l.SecurityDirOffset - afterChecksum);
            int afterDir = l.SecurityDirOffset + 8;
            h.AppendData(f, afterDir, l.SizeOfHeaders - afterDir);
        }
        long sum = l.SizeOfHeaders;
        foreach (var s in l.Sections.Where(s => s.Size > 0).OrderBy(s => s.Ptr))
        {
            if (s.Ptr < 0 || (long)s.Ptr + s.Size > f.Length) throw new InvalidDataException("Section points outside the file.");
            h.AppendData(f, s.Ptr, s.Size);
            sum += s.Size;
        }
        long certSize = l.SecurityDirOffset < 0 ? 0 : l.CertTableSize;
        if (f.Length > sum)
        {
            if (f.Length < sum + certSize) throw new InvalidDataException("Certificate table overlaps image data.");
            long extra = f.Length - certSize - sum;
            if (extra > 0) h.AppendData(f, (int)sum, (int)extra);
        }
        return h.GetHashAndReset();
    }

    /// <summary>The contiguous hash Windows computes; equals FirmwareHash for normally linked images.</summary>
    public static byte[] WindowsHash(byte[] f)
    {
        var l = PeLayout.Parse(f);
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(f, 0, l.ChecksumOffset);
        int a = l.ChecksumOffset + 4;
        int end = (l.SecurityDirOffset >= 0 && l.CertTableSize > 0) ? (int)l.CertTableOffset : f.Length;
        if (l.SecurityDirOffset < 0) h.AppendData(f, a, end - a);
        else
        {
            h.AppendData(f, a, l.SecurityDirOffset - a);
            int b = l.SecurityDirOffset + 8;
            h.AppendData(f, b, end - b);
        }
        return h.GetHashAndReset();
    }

    public static byte[] StripSignature(byte[] input)
    {
        var f = (byte[])input.Clone();
        var l = PeLayout.Parse(f);
        if (l.SecurityDirOffset < 0 || l.CertTableSize == 0) return f;
        if (l.CertTableOffset + (long)l.CertTableSize != f.Length)
            throw new InvalidDataException("Existing signature is not at the end of the file; cannot strip it safely.");
        Array.Resize(ref f, (int)l.CertTableOffset);
        Array.Clear(f, l.SecurityDirOffset, 8);
        return f;
    }

    public static byte[] Sign(byte[] input, X509Certificate2 signer)
    {
        var f = StripSignature(input);
        int pad = (8 - f.Length % 8) % 8;
        if (pad > 0) Array.Resize(ref f, f.Length + pad);
        var l = PeLayout.Parse(f);
        if (l.SecurityDirOffset < 0) throw new InvalidDataException("This image has no certificate-table slot and cannot be signed.");
        byte[] pkcs7 = BuildSignedData(FirmwareHash(f, l), signer);
        int certLen = 8 + pkcs7.Length;
        int certPadded = (certLen + 7) & ~7;
        var o = new byte[f.Length + certPadded];
        Buffer.BlockCopy(f, 0, o, 0, f.Length);
        int w = f.Length;
        BitConverter.GetBytes((uint)certLen).CopyTo(o, w);
        BitConverter.GetBytes((ushort)0x0200).CopyTo(o, w + 4);
        BitConverter.GetBytes((ushort)0x0002).CopyTo(o, w + 6);
        Buffer.BlockCopy(pkcs7, 0, o, w + 8, pkcs7.Length);
        BitConverter.GetBytes((uint)f.Length).CopyTo(o, l.SecurityDirOffset);
        BitConverter.GetBytes((uint)certPadded).CopyTo(o, l.SecurityDirOffset + 4);
        BitConverter.GetBytes(PeChecksum(o, l.ChecksumOffset)).CopyTo(o, l.ChecksumOffset);
        return o;
    }

    public static byte[]? GetPkcs7(byte[] f)
    {
        var l = PeLayout.Parse(f);
        if (l.SecurityDirOffset < 0 || l.CertTableSize < 8) return null;
        int off = (int)l.CertTableOffset;
        uint len = BitConverter.ToUInt32(f, off);
        if (len < 8 || off + len > f.Length) return null;
        return f.AsSpan(off + 8, (int)len - 8).ToArray();
    }

    /// <summary>Checks the embedded signature: right image hash, right signer, valid RSA signature.</summary>
    public static bool VerifyEmbedded(byte[] f, X509Certificate2 expectedSigner, out string reason)
    {
        var p7 = GetPkcs7(f);
        if (p7 == null) { reason = "not signed"; return false; }
        byte[] spc = BuildSpcIndirectData(FirmwareHash(f));
        if (Find(p7, spc) < 0) { reason = "image hash does not match the signature (file changed after signing)"; return false; }
        if (Find(p7, expectedSigner.RawData) < 0) { reason = "signed with a different key"; return false; }
        byte[] toSign = Der.SetOf(0x31, BuildAuthAttributes(spc));
        byte[] inSigner = Der.SetOf(0xA0, BuildAuthAttributes(spc));
        int at = Find(p7, inSigner);
        if (at < 0) { reason = "unexpected signature layout"; return false; }
        int p = at + inSigner.Length;
        p += Der.Element(p7, p).Length;
        byte[] sig = Der.Content(Der.Element(p7, p));
        using var rsa = expectedSigner.GetRSAPublicKey()!;
        if (!rsa.VerifyData(toSign, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) { reason = "RSA signature is invalid"; return false; }
        reason = "OK";
        return true;
    }

    internal static int Find(byte[] haystack, byte[] needle) => ((ReadOnlySpan<byte>)haystack).IndexOf((ReadOnlySpan<byte>)needle);

    internal static byte[] BuildSpcIndirectData(byte[] sha256)
    {
        byte[] obsolete = Encoding.BigEndianUnicode.GetBytes("<<<Obsolete>>>");
        byte[] peImageData = Der.Seq(new byte[] { 0x03, 0x01, 0x00 }, Der.Ctx(0, Der.Ctx(2, Der.Tlv(0x80, obsolete))));
        byte[] attr = Der.Seq(Der.Oid(Oids.SpcPeImageData), peImageData);
        byte[] digestInfo = Der.Seq(Der.Seq(Der.Oid(Oids.Sha256), Der.Null()), Der.OctetString(sha256));
        return Der.Seq(attr, digestInfo);
    }

    private static List<byte[]> BuildAuthAttributes(byte[] spc)
    {
        byte[] spcValue = Der.Content(spc);
        return new List<byte[]>
        {
            Der.Seq(Der.Oid(Oids.ContentType), Der.Set(Der.Oid(Oids.SpcIndirectData))),
            Der.Seq(Der.Oid(Oids.SpcSpOpusInfo), Der.Set(Der.Seq())),
            Der.Seq(Der.Oid(Oids.SpcStatementType), Der.Set(Der.Seq(Der.Oid(Oids.SpcIndividualCodeSigning)))),
            Der.Seq(Der.Oid(Oids.MessageDigest), Der.Set(Der.OctetString(SHA256.HashData(spcValue)))),
        };
    }

    internal static byte[] BuildSignedData(byte[] imageHash, X509Certificate2 signer)
    {
        using var rsa = signer.GetRSAPrivateKey() ?? throw new InvalidOperationException("Signing certificate has no RSA private key.");
        byte[] spc = BuildSpcIndirectData(imageHash);
        var attrs = BuildAuthAttributes(spc);
        byte[] sig = rsa.SignData(Der.SetOf(0x31, attrs), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        byte[] sha256Alg = Der.Seq(Der.Oid(Oids.Sha256), Der.Null());
        byte[] signerInfo = Der.Seq(Der.SmallInt(1), Der.IssuerAndSerial(signer.RawData), sha256Alg,
            Der.SetOf(0xA0, attrs), Der.Seq(Der.Oid(Oids.RsaEncryption), Der.Null()), Der.OctetString(sig));
        byte[] signedData = Der.Seq(Der.SmallInt(1), Der.Set(sha256Alg),
            Der.Seq(Der.Oid(Oids.SpcIndirectData), Der.Ctx(0, spc)), Der.Ctx(0, signer.RawData), Der.Set(signerInfo));
        return Der.Seq(Der.Oid(Oids.SignedData), Der.Ctx(0, signedData));
    }

    private static uint PeChecksum(byte[] f, int checksumOffset)
    {
        ulong sum = 0;
        for (int i = 0; i < f.Length; i += 2)
        {
            if (i == checksumOffset || i == checksumOffset + 2) continue;
            uint word = f[i] | (uint)((i + 1 < f.Length ? f[i + 1] : 0) << 8);
            sum += word;
            sum = (sum & 0xFFFF) + (sum >> 16);
        }
        sum = (sum & 0xFFFF) + (sum >> 16);
        return (uint)(sum + (ulong)f.Length);
    }

    /// <summary>Apple "fat" EFI binaries: returns the x86_64 slice, otherwise the input.</summary>
    public static byte[] ExtractX64Slice(byte[] f)
    {
        if (f.Length < 8 || BitConverter.ToUInt32(f, 0) != 0x0EF1FAB9) return f;
        uint count = BitConverter.ToUInt32(f, 4);
        for (int i = 0; i < count; i++)
        {
            int e = 8 + i * 20;
            if (e + 20 > f.Length) break;
            uint cpu = BitConverter.ToUInt32(f, e);
            int off = BitConverter.ToInt32(f, e + 8);
            int size = BitConverter.ToInt32(f, e + 12);
            if (cpu == 0x01000007 && off > 0 && off + (long)size <= f.Length) return f.AsSpan(off, size).ToArray();
        }
        throw new InvalidDataException("Fat EFI binary has no x86_64 slice.");
    }
}
