#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HackWizard.Core.SecureBoot;

/// <summary>Minimal DER encoder/reader: enough ASN.1 for Authenticode (EFI binaries) and UEFI authenticated variables.</summary>
internal static class Der
{
    public static byte[] Tlv(byte tag, params byte[][] parts)
    {
        int len = 0;
        foreach (var p in parts) len += p.Length;
        using var ms = new MemoryStream(len + 6);
        ms.WriteByte(tag);
        WriteLength(ms, len);
        foreach (var p in parts) ms.Write(p, 0, p.Length);
        return ms.ToArray();
    }

    private static void WriteLength(Stream s, int len)
    {
        if (len < 0x80) { s.WriteByte((byte)len); return; }
        var tmp = new List<byte>();
        for (int v = len; v > 0; v >>= 8) tmp.Insert(0, (byte)(v & 0xFF));
        s.WriteByte((byte)(0x80 | tmp.Count));
        foreach (var b in tmp) s.WriteByte(b);
    }

    public static byte[] Seq(params byte[][] p) => Tlv(0x30, p);
    public static byte[] Set(params byte[][] p) => Tlv(0x31, p);
    public static byte[] SetOf(byte tag, IEnumerable<byte[]> items) => Tlv(tag, items.OrderBy(x => x, ByteComparer.Instance).ToArray());
    public static byte[] Ctx(int n, params byte[][] p) => Tlv((byte)(0xA0 | n), p);
    public static byte[] Null() => new byte[] { 0x05, 0x00 };
    public static byte[] OctetString(byte[] v) => Tlv(0x04, v);
    public static byte[] SmallInt(byte v) => new byte[] { 0x02, 0x01, v };

    public static byte[] Oid(string dotted)
    {
        var arcs = dotted.Split('.').Select(ulong.Parse).ToArray();
        var body = new List<byte>();
        AddArc(body, arcs[0] * 40 + arcs[1]);
        for (int i = 2; i < arcs.Length; i++) AddArc(body, arcs[i]);
        return Tlv(0x06, body.ToArray());
    }

    private static void AddArc(List<byte> body, ulong v)
    {
        var stack = new Stack<byte>();
        stack.Push((byte)(v & 0x7F));
        for (v >>= 7; v > 0; v >>= 7) stack.Push((byte)(0x80 | (v & 0x7F)));
        body.AddRange(stack);
    }

    public static (byte Tag, int HeaderLength, int Length) Header(byte[] d, int off)
    {
        if (off + 2 > d.Length) throw new InvalidDataException("Truncated DER.");
        byte tag = d[off];
        int l = d[off + 1];
        if (l < 0x80) return (tag, 2, l);
        int n = l & 0x7F;
        if (n == 0 || n > 4 || off + 2 + n > d.Length) throw new InvalidDataException("Bad DER length.");
        int len = 0;
        for (int i = 0; i < n; i++) len = (len << 8) | d[off + 2 + i];
        return (tag, 2 + n, len);
    }

    public static byte[] Element(byte[] d, int off)
    {
        var (_, h, l) = Header(d, off);
        return d.AsSpan(off, h + l).ToArray();
    }

    public static byte[] Content(byte[] tlv)
    {
        var (_, h, l) = Header(tlv, 0);
        return tlv.AsSpan(h, l).ToArray();
    }

    /// <summary>IssuerAndSerialNumber taken verbatim from a certificate.</summary>
    public static byte[] IssuerAndSerial(byte[] certDer)
    {
        var (_, h0, _) = Header(certDer, 0);
        int p = h0;
        var (_, h1, _) = Header(certDer, p);
        p += h1;
        var first = Header(certDer, p);
        if (first.Tag == 0xA0) p += first.HeaderLength + first.Length;
        var serial = Element(certDer, p); p += serial.Length;
        var alg = Header(certDer, p); p += alg.HeaderLength + alg.Length;
        var issuer = Element(certDer, p);
        return Seq(issuer, serial);
    }

    internal sealed class ByteComparer : IComparer<byte[]>
    {
        public static readonly ByteComparer Instance = new();
        public int Compare(byte[]? a, byte[]? b)
        {
            a ??= Array.Empty<byte>(); b ??= Array.Empty<byte>();
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++) if (a[i] != b[i]) return a[i].CompareTo(b[i]);
            return a.Length.CompareTo(b.Length);
        }
    }
}

internal static class Oids
{
    public const string Sha256 = "2.16.840.1.101.3.4.2.1";
    public const string RsaEncryption = "1.2.840.113549.1.1.1";
    public const string Data = "1.2.840.113549.1.7.1";
    public const string SignedData = "1.2.840.113549.1.7.2";
    public const string ContentType = "1.2.840.113549.1.9.3";
    public const string MessageDigest = "1.2.840.113549.1.9.4";
    public const string SpcIndirectData = "1.3.6.1.4.1.311.2.1.4";
    public const string SpcStatementType = "1.3.6.1.4.1.311.2.1.11";
    public const string SpcSpOpusInfo = "1.3.6.1.4.1.311.2.1.12";
    public const string SpcPeImageData = "1.3.6.1.4.1.311.2.1.15";
    public const string SpcIndividualCodeSigning = "1.3.6.1.4.1.311.2.1.21";
}
